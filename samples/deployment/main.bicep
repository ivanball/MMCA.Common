// ─────────────────────────────────────────────────────────────────────────────
// REFERENCE SAMPLE (rubric §17) — a minimal, single-service deployment that wires the
// patterns an MMCA.Common-based app uses: Container Apps pulling from ACR via a
// user-assigned managed identity (no admin creds), runtime secrets in Key Vault (read via
// the same identity, no plaintext app secrets), workspace-based App Insights, Basic-tier SQL
// with Entra-only authentication, cost-attribution tags, and a monthly budget with alerts. The full multi-service worked
// version is MMCA.ADC/infra/main.bicep. Adapt 'myapp' and add services as needed.
//
// Deploy order: foundation.bicep (once) → build & push the image to ACR → main.bicep (per release).
// The app UAMI + its AcrPull/Key Vault role assignments are bootstrapped OUT OF BAND (see
// DEPLOYMENT.md) — the deploy principal has Contributor but not role-assignment-write, so this
// template references the identity as `existing`.
// ─────────────────────────────────────────────────────────────────────────────
targetScope = 'resourceGroup'

@minLength(1)
@maxLength(10)
param environmentName string
@minLength(1)
param location string = resourceGroup().location

@description('ACR + Log Analytics from foundation.bicep')
param acrName string
param logAnalyticsName string

@description('Full image reference, e.g. myappxxx.azurecr.io/api:<sha>')
param containerImage string

@description('Resource id of the pre-created user-assigned managed identity the app runs as')
param appIdentityResourceId string

@description('Display name of the Microsoft Entra group that administers the SQL server (a group, so access follows membership)')
param sqlEntraAdminLogin string
@description('Object id of that Entra group (or of a user or service principal when sqlEntraAdminPrincipalType says so)')
param sqlEntraAdminObjectId string
@allowed([ 'Group', 'User', 'Application' ])
param sqlEntraAdminPrincipalType string = 'Group'

@description('Set > 0 to create a monthly budget with 80%/100% alerts')
param monthlyBudgetAmount int = 200
@description('Email for budget + SLO alerts; leave empty to create the rules without notification')
param alertEmail string = ''
@description('Tokens per 15 min across the MMCA.Common.AI meter that should page (0 disables nothing: the rule is always created). Size it from your own baseline; 200k is a placeholder.')
param aiTokenAlertThreshold int = 200000
@description('Failed password sign-ins per 15 min (mmca.auth.signin) that should page. Size it from your own baseline; 25 is a placeholder.')
param signInFailureAlertThreshold int = 25
@description('Integration events dead-lettered per 15 min (broker.fault.count) that should page. Every dead letter is a lost event until an operator replays it, so the placeholder pages on the first one.')
param brokerFaultAlertThreshold int = 0

var resourceToken = toLower(uniqueString(resourceGroup().id, environmentName))
var prefix = 'myapp-${environmentName}'
var commonTags = {
  application: 'myapp'
  environment: environmentName
  component: 'my-component'
  managedBy: 'bicep'
  costCenter: 'my-cost-center'
}

resource acr 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = { name: acrName }
resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = { name: logAnalyticsName }

// The app UAMI, read for its client id (the SQL connection string names it). It may live in another
// resource group or subscription, so the scope comes from its resource id.
var appIdentityIdSegments = split(appIdentityResourceId, '/')
resource appIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: last(appIdentityIdSegments)
  scope: resourceGroup(appIdentityIdSegments[2], appIdentityIdSegments[4])
}

// Workspace-based Application Insights. The app ships telemetry here through
// builder.AddAzureMonitorExporter() (MMCA.Common.Azure), called after AddServiceDefaults(); a host
// that receives APPLICATIONINSIGHTS_CONNECTION_STRING without that call fails at startup.
resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: '${prefix}-appi-${resourceToken}'
  location: location
  tags: commonTags
  kind: 'web'
  properties: { Application_Type: 'web', WorkspaceResourceId: logAnalytics.id }
}

// Runtime secrets live in Key Vault (RBAC-authorized); the app reads them via its UAMI (Key Vault
// Secrets User, granted out of band). No plaintext Container App secrets.
//
// Purge protection: a deleted vault, and every secret in it, stays recoverable for the full
// soft-delete retention and cannot be purged early by anyone, whatever role they hold. It cannot be
// switched off once on, and the vault name stays reserved until the retention ends, so a teardown and
// redeploy under the same environmentName waits for that window (or recovers the vault instead).
//
// Network: the data plane is default-deny. AzureServices bypass admits trusted Azure services only;
// the deployment's own secret write below goes through Azure Resource Manager, not the data plane, so
// it is unaffected. Nothing else reaches the vault until you add the rule for YOUR network, the same
// posture as the SQL server below. PLACEHOLDER, pick one:
//   - Preferred: run the Container Apps environment in a VNet and give the vault a private endpoint.
//   - Or allow the app subnet (it needs the Microsoft.KeyVault service endpoint):
//       virtualNetworkRules: [ { id: '<app subnet resource id>' } ]
//   - Or allow the environment's fixed egress address (for example a NAT gateway public IP):
//       ipRules: [ { value: '<egress ip>' } ]
// Until one of these is in place, the Container App cannot resolve its Key Vault secret reference.
resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: 'myapp${resourceToken}'
  location: location
  tags: commonTags
  properties: {
    sku: { family: 'A', name: 'standard' }
    tenantId: subscription().tenantId
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 90
    enablePurgeProtection: true
    networkAcls: {
      defaultAction: 'Deny'
      bypass: 'AzureServices'
      ipRules: []
      virtualNetworkRules: []
    }
  }
}

// Key Vault audit trail to the workspace: every secret get/set/delete with the calling identity, so a
// secret read that is neither an app start nor a deploy is visible after the fact. AuditEvent only:
// AllMetrics carries no security signal. diagnosticSettings is an extension resource scoped to the vault.
resource keyVaultDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  scope: keyVault
  name: 'kv-audit-to-log-analytics'
  properties: {
    workspaceId: logAnalytics.id
    logs: [
      {
        category: 'AuditEvent'
        enabled: true
      }
    ]
  }
}

resource sqlServer 'Microsoft.Sql/servers@2023-08-01-preview' = {
  name: '${prefix}-sql-${resourceToken}'
  location: location
  tags: commonTags
  properties: {
    // Entra-only authentication: the server has no SQL login and no password. People connect as
    // members of the Entra admin group; the app connects as its UAMI, a contained user of its own
    // database, never a server administrator (the one-time database user step in DEPLOYMENT.md).
    administrators: {
      administratorType: 'ActiveDirectory'
      azureADOnlyAuthentication: true
      login: sqlEntraAdminLogin
      sid: sqlEntraAdminObjectId
      principalType: sqlEntraAdminPrincipalType
      tenantId: subscription().tenantId
    }
  }
}

resource appDb 'Microsoft.Sql/servers/databases@2023-08-01-preview' = {
  parent: sqlServer
  name: 'MyApp'
  location: location
  tags: commonTags
  sku: { name: 'Basic', tier: 'Basic' } // §31: cheap tier sized to measured load, not worst case
}

// The runtime connection string is composed here and stored ONLY in Key Vault. It carries no
// password: the app signs in as its UAMI (Authentication=Active Directory Managed Identity, User Id =
// the UAMI client id), which needs MMCA.Common.Azure referenced for the SqlClient Entra provider. It
// stays a Key Vault reference so every runtime setting the app treats as sensitive binds the same way.
// The Container App below binds it by reference (keyVaultUrl + the app UAMI). Writing the secret
// needs the DEPLOY principal to hold Key Vault Secrets Officer on the vault; reading it at runtime
// needs the APP UAMI to hold Key Vault Secrets User (both granted out of band, see DEPLOYMENT.md and
// the header note above).
var appSqlConnectionString = 'Server=tcp:${sqlServer.properties.fullyQualifiedDomainName},1433;Database=${appDb.name};Authentication=Active Directory Managed Identity;User Id=${appIdentity.properties.clientId};Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;'

resource kvSqlConn 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'sql-conn'
  properties: { value: appSqlConnectionString }
}

// SQL network access: this sample declares NO firewall rule, so nothing can reach the server until
// you add the rule for YOUR network. Do not use the 0.0.0.0 "allow Azure services" rule: it admits
// connection attempts from every Azure-hosted machine in every tenant. PLACEHOLDER, pick one:
//   - Preferred: run the Container Apps environment in a VNet and give the server a private endpoint
//     (then set publicNetworkAccess: 'Disabled' on sqlServer), or allow the app subnet only:
//       resource sqlAppSubnetRule 'Microsoft.Sql/servers/virtualNetworkRules@2023-08-01-preview' = {
//         parent: sqlServer
//         name: 'app-subnet'
//         properties: { virtualNetworkSubnetId: '<app subnet resource id>' }
//       }
//   - Or allow the environment's fixed egress address (for example a NAT gateway public IP):
//       resource sqlAppEgressRule 'Microsoft.Sql/servers/firewallRules@2023-08-01-preview' = {
//         parent: sqlServer
//         name: 'app-egress'
//         properties: { startIpAddress: '<egress ip>', endIpAddress: '<egress ip>' }
//       }

// SQL server audit to the workspace, so every sign-in to the server, failed or not, is recorded outside
// the database where no SQL principal can rewrite it. Two resources, both required:
//   1. a diagnosticSettings on the server's MASTER database carrying SQLSecurityAuditEvents (server
//      audit events for every database surface through master), and
//   2. auditingSettings with isAzureMonitorTargetEnabled, which turns auditing on and routes it to that
//      setting. The dependsOn makes the sink exist before auditing is switched on.
// Only the two authentication groups are audited: they are the security signal, and they keep workspace
// ingestion small. Add BATCH_COMPLETED_GROUP if you also need a statement trail, and size the
// workspace's daily cap for it.
resource sqlMasterDatabase 'Microsoft.Sql/servers/databases@2023-08-01-preview' existing = {
  parent: sqlServer
  name: 'master'
}

resource sqlAuditDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  scope: sqlMasterDatabase
  name: 'sql-audit-to-log-analytics'
  properties: {
    workspaceId: logAnalytics.id
    logs: [
      {
        category: 'SQLSecurityAuditEvents'
        enabled: true
      }
    ]
  }
}

resource sqlAuditingSettings 'Microsoft.Sql/servers/auditingSettings@2023-08-01-preview' = {
  parent: sqlServer
  name: 'default'
  properties: {
    state: 'Enabled'
    isAzureMonitorTargetEnabled: true
    auditActionsAndGroups: [
      'SUCCESSFUL_DATABASE_AUTHENTICATION_GROUP'
      'FAILED_DATABASE_AUTHENTICATION_GROUP'
    ]
  }
  dependsOn: [ sqlAuditDiagnostics ]
}

resource caEnv 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: '${prefix}-cae-${resourceToken}'
  location: location
  tags: commonTags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalytics.properties.customerId
        sharedKey: logAnalytics.listKeys().primarySharedKey
      }
    }
  }
}

resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${prefix}-api'
  location: location
  tags: commonTags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${appIdentityResourceId}': {} }
  }
  properties: {
    managedEnvironmentId: caEnv.id
    configuration: {
      ingress: { external: true, targetPort: 8080, transport: 'auto' }
      // Pull from ACR with the UAMI's AcrPull — no registry admin password.
      registries: [ { server: acr.properties.loginServer, identity: appIdentityResourceId } ]
      // Runtime secrets are Key Vault references resolved by the platform at revision start using
      // the same UAMI (it needs Key Vault Secrets User on the vault, granted out of band). The
      // value is never stored as a plaintext Container App secret.
      secrets: [
        { name: 'sql-conn', keyVaultUrl: kvSqlConn.properties.secretUri, identity: appIdentityResourceId }
      ]
    }
    template: {
      containers: [
        {
          name: 'api'
          image: containerImage
          resources: { cpu: json('0.5'), memory: '1Gi' }
          env: [
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
            // Key Vault reference: the value never appears in template output or app config.
            { name: 'ConnectionStrings__SQLServerConnectionString', secretRef: 'sql-conn' }
            // §31: raise idle outbox polling in deployed envs (real messages still flow in ~5s).
            { name: 'Outbox__PollingIntervalSeconds', value: '300' }
          ]
          // Health probes (§29) on the endpoints MapDefaultEndpoints serves. Startup and liveness use
          // /alive, which checks the process only, so a database outage never restarts the replica.
          // Readiness uses /health/ready, which also checks the dependencies, so a new revision takes
          // traffic only once it can serve. Startup allows about 2.5 minutes for a cold start.
          // A host that serves HTTP/2 cleartext only on 8080 needs a separate HTTP/1.1 probe port:
          // set HealthProbe__Port (ConfigureEndpointsWithHealthProbe) and point the probes at it.
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/alive', port: 8080, scheme: 'HTTP' }
              initialDelaySeconds: 5
              periodSeconds: 5
              timeoutSeconds: 3
              failureThreshold: 30
            }
            {
              type: 'Liveness'
              httpGet: { path: '/alive', port: 8080, scheme: 'HTTP' }
              periodSeconds: 30
              timeoutSeconds: 3
              failureThreshold: 3
            }
            {
              type: 'Readiness'
              httpGet: { path: '/health/ready', port: 8080, scheme: 'HTTP' }
              initialDelaySeconds: 3
              periodSeconds: 30
              timeoutSeconds: 6
              successThreshold: 1
              failureThreshold: 3
            }
          ]
        }
      ]
      // §29/§31: one replica is a documented, cost-conscious posture; scale rules backed by real load.
      scale: { minReplicas: 1, maxReplicas: 2 }
    }
  }
}

// SLO alerting (§13/§29): failed-request + latency metric alerts wired to an action group.
resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = if (!empty(alertEmail)) {
  name: '${prefix}-alerts'
  location: 'global'
  properties: {
    groupShortName: 'myappalerts'
    enabled: true
    emailReceivers: [ { name: 'ops', emailAddress: alertEmail, useCommonAlertSchema: true } ]
  }
}

// SLO and security-signal log-search alerts over the Log Analytics workspace (§13). Log-search
// rules rather than metric alerts because a metric alert cannot express a status-code or URL
// predicate, and at low traffic
// the un-predicated rules page on routine, non-incident requests: a 401 from an expired token and a
// 499 from a client that navigated away both count as failed requests. Every rule here has a
// matching triage section in OPERATIONS.md, and ObservabilityConventionTestsBase fails the build if
// one is added, renamed or re-tiered without the other moving with it.
//
// Thresholds are PLACEHOLDERS sized for a small single-service app. Set them from your own
// baseline: an alert that pages on normal traffic gets muted, and a muted alert is worse than none.
var sloAlertSpecs = [
  {
    key: 'failed-requests'
    description: 'Elevated failed HTTP requests over 15 min, excluding 401 (expired or absent auth) and 499 (client disconnected mid-request).'
    query: 'AppRequests | where Success == false | where ResultCode !in ("401", "499")'
    timeAggregation: 'Count'
    metricMeasureColumn: ''
    threshold: 10
    severity: 2
  }
  {
    key: 'server-response-time'
    description: 'Average server response time above 3s over 15 min. Exclude any long-lived connection endpoint (a SignalR hub reports its CONNECTION LIFETIME as request duration) before trusting this number.'
    query: 'AppRequests | summarize AggregatedValue = avg(DurationMs) | where isnotnull(AggregatedValue)'
    timeAggregation: 'Average'
    metricMeasureColumn: 'AggregatedValue'
    threshold: 3000
    severity: 3
  }
  {
    key: 'availability'
    description: 'More than 5% of HTTP requests failed over 15 min: the user-visible availability SLO, expressed as a rate so a traffic spike does not page on its own.'
    query: 'AppRequests | summarize AggregatedValue = 100.0 * countif(Success == false) / count() | where isnotnull(AggregatedValue)'
    timeAggregation: 'Average'
    metricMeasureColumn: 'AggregatedValue'
    threshold: 5
    severity: 1
  }
  {
    // The two counters MMCA.Common.AI publishes (see AiUsageMeter). Inert unless the app adds the
    // optional AI package and enables Ai:Enabled, so the rule is safe to provision either way.
    key: 'ai-token-spend'
    description: 'Language-model token spend over 15 min is above the configured ceiling: a runaway loop, a prompt regression, or genuine growth that the budget has not caught up with.'
    query: 'AppMetrics | where Name in ("mmca.ai.input_tokens", "mmca.ai.output_tokens") | summarize AggregatedValue = sum(Sum) | where isnotnull(AggregatedValue)'
    timeAggregation: 'Total'
    metricMeasureColumn: 'AggregatedValue'
    threshold: aiTokenAlertThreshold
    severity: 3
  }
  {
    // Security signal, not an SLO: failed password sign-ins from the framework's own counter
    // (mmca.auth.signin on the MMCA.Common.Auth meter, one increment per LoginAsync, tag outcome).
    // Metrics are not trace-sampled, so the sum is the real number of failed attempts. Kept in this
    // array so it shares the action group, the workbook tile and the runbook pairing gate.
    key: 'signin-failures'
    description: 'Failed password sign-ins (mmca.auth.signin outcome invalid_credentials, locked_out or second_factor_failed) above the ceiling over 15 min: credential stuffing, password spraying, second-factor guessing, or a lockout storm.'
    query: 'AppMetrics | where Name == "mmca.auth.signin" | where tostring(Properties["outcome"]) in ("invalid_credentials", "locked_out", "second_factor_failed") | summarize AggregatedValue = sum(Sum) | where isnotnull(AggregatedValue)'
    timeAggregation: 'Total'
    metricMeasureColumn: 'AggregatedValue'
    threshold: signInFailureAlertThreshold
    severity: 2
  }
  {
    // Consumer health: every integration event the framework dead-letters, whether its handlers
    // failed through every retry and redelivery or the pipeline refused it before any handler ran
    // (broker.fault.count on the MMCA.Common.Broker meter, which the framework telemetry always
    // subscribes; tags event_type, queue and reason). This sample deploys no broker, so the rule
    // stays quiet until a host wires one, and is safe to provision either way.
    key: 'broker-faults'
    description: 'Integration events dead-lettered (broker.fault.count) above the ceiling over 15 min: a consumer handler failing on every delivery, a downstream dependency that stayed down through every redelivery, or a message refused before any handler ran (unknown event, undeserializable body, past the inbox horizon, unverified origin). Split by the reason tag.'
    query: 'AppMetrics | where Name == "broker.fault.count" | summarize AggregatedValue = sum(Sum) | where isnotnull(AggregatedValue)'
    timeAggregation: 'Total'
    metricMeasureColumn: 'AggregatedValue'
    threshold: brokerFaultAlertThreshold
    severity: 2
  }
]

resource sloAlerts 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = [
  for spec in sloAlertSpecs: {
    // The rule name is part of its identity in Azure: renaming one creates a SECOND rule beside the
    // live one rather than updating it. Keep these stable once deployed.
    name: '${prefix}-alert-${spec.key}'
    location: location
    tags: commonTags
    properties: {
      displayName: '${prefix}-alert-${spec.key}'
      description: spec.description
      severity: spec.severity
      enabled: true
      scopes: [ logAnalytics.id ]
      // Evaluated on the same cadence as the window it reads (FinOps, §31): a scheduled-query rule
      // is billed per evaluation, so a 5-min frequency over a 15-min window pays three times for
      // overlapping looks at the same data.
      evaluationFrequency: 'PT15M'
      windowSize: 'PT15M'
      autoMitigate: true
      criteria: {
        allOf: [
          // metricMeasureColumn is set only for the rules that evaluate an aggregate. Omitting it
          // (the empty-string case) makes the rule count returned ROWS, which is what a
          // failure-count rule wants; supplying it evaluates the named aggregated column instead.
          // union() is how Bicep expresses "add this property only sometimes".
          union(
            {
              query: spec.query
              timeAggregation: spec.timeAggregation
              operator: 'GreaterThan'
              threshold: spec.threshold
              failingPeriods: {
                numberOfEvaluationPeriods: 1
                minFailingPeriodsToAlert: 1
              }
            },
            empty(spec.metricMeasureColumn) ? {} : { metricMeasureColumn: spec.metricMeasureColumn }
          )
        ]
      }
      // With no alertEmail the rules are still created and still fire; they just notify nobody,
      // which is the useful half of the sample for an environment that has no on-call yet.
      actions: {
        actionGroups: empty(alertEmail) ? [] : [ actionGroup.id ]
      }
    }
  }
]

// SLO workbook (§13): the operator-facing view of the same alert signals. Every tile is generated
// from sloAlertSpecs and runs that spec's own KQL against the same workspace the rules scope to, so
// adding an alert adds its tile and a tile cannot drift from the query that pages. The time range
// defaults to the 15-minute window the rules evaluate; widen it in the portal to see the trend.
var sloWorkbookTiles = [
  for spec in sloAlertSpecs: {
    type: 3
    name: 'slo-${spec.key}'
    content: {
      version: 'KqlItem/1.0'
      title: '${prefix}-alert-${spec.key} (sev ${spec.severity}): fires when ${spec.timeAggregation} > ${spec.threshold}'
      query: spec.query
      size: 1
      queryType: 0
      resourceType: 'microsoft.operationalinsights/workspaces'
      timeContextFromParameter: 'TimeRange'
      visualization: 'table'
    }
  }
]

var sloWorkbookContent = {
  version: 'Notebook/1.0'
  items: concat(
    [
      {
        type: 9
        name: 'parameters'
        content: {
          version: 'KqlParameterItem/1.0'
          parameters: [
            {
              id: 'slo-time-range'
              version: 'KqlParameterItem/1.0'
              name: 'TimeRange'
              type: 4
              isRequired: true
              value: { durationMs: 900000 }
              typeSettings: { selectableValues: [ { durationMs: 900000 }, { durationMs: 3600000 }, { durationMs: 86400000 }, { durationMs: 604800000 } ] }
            }
          ]
          style: 'pills'
          queryType: 0
          resourceType: 'microsoft.operationalinsights/workspaces'
        }
      }
    ],
    sloWorkbookTiles
  )
  fallbackResourceIds: [ logAnalytics.id ]
}

resource sloWorkbook 'Microsoft.Insights/workbooks@2023-06-01' = {
  // A workbook's resource name must be a GUID; deriving it keeps redeploys updating the same one.
  name: guid(resourceGroup().id, prefix, 'slo-workbook')
  location: location
  tags: commonTags
  kind: 'shared'
  properties: {
    displayName: '${prefix} SLO alerts'
    category: 'workbook'
    version: '1.0'
    sourceId: logAnalytics.id
    serializedData: string(sloWorkbookContent)
  }
}

// FinOps (§31): a budget so the bill cannot surprise you. 80% actual + 100% forecasted alerts.
resource budget 'Microsoft.Consumption/budgets@2023-11-01' = if (monthlyBudgetAmount > 0) {
  name: '${prefix}-monthly'
  properties: {
    category: 'Cost'
    amount: monthlyBudgetAmount
    timeGrain: 'Monthly'
    timePeriod: { startDate: '2026-01-01' } // set to your budget inception (fixed at creation)
    notifications: {
      actual80: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 80
        thresholdType: 'Actual'
        contactEmails: empty(alertEmail) ? [] : [ alertEmail ]
      }
      forecast100: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 100
        thresholdType: 'Forecasted'
        contactEmails: empty(alertEmail) ? [] : [ alertEmail ]
      }
    }
  }
}

output apiFqdn string = api.properties.configuration.ingress.fqdn
output keyVaultName string = keyVault.name
