// Fixture for CostTagConventionTestsBaseTests: the tagged per-service loop is present, but a database
// added as its own resource outside that loop carries no service tag. The existing master database
// and a child backup policy must not be judged.
var commonTags = {
  application: 'fixture'
}

resource sqlMasterDatabase 'Microsoft.Sql/servers/databases@2023-08-01-preview' existing = {
  parent: sqlServer
  name: 'master'
}

resource sqlDatabases 'Microsoft.Sql/servers/databases@2023-08-01-preview' = [
  for dbName in databaseNames: {
    parent: sqlServer
    name: dbName
    // Fixture_Catalog -> catalog.
    tags: union(commonTags, { service: toLower(replace(dbName, 'Fixture_', '')) })
    location: location
  }
]

resource reportingDatabase 'Microsoft.Sql/servers/databases@2023-08-01-preview' = {
  parent: sqlServer
  name: 'Fixture_Reporting'
  location: location
  tags: commonTags
}

resource sqlDatabaseLtr 'Microsoft.Sql/servers/databases/backupLongTermRetentionPolicies@2023-08-01-preview' = [
  for (dbName, i) in databaseNames: {
    parent: sqlDatabases[i]
    name: 'default'
  }
]

resource catalogApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-fixture-catalog'
  tags: union(commonTags, { service: 'catalog' })
}
