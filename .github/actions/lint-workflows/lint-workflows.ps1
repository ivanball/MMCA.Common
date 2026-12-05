#Requires -Version 7
<#
.SYNOPSIS
  Workflow guardrail lint (AI-7e, CI-105, CI-110): every `uses:` is pinned, no `${{ }}` expression
  sits in a `run:` body, and every actions/checkout step decides explicitly what happens to the token.

.DESCRIPTION
  The single copy of the rules MMCA.Common, MMCA.ADC, MMCA.Store and MMCA.Helpdesk run over their
  own workflows, through the lint-workflows composite action beside this script (a rule change
  lands once, here, and reaches a consumer when it moves its action pin).

  Three rules, checked line by line over every *.yml / *.yaml file under the given directory:

  1. Every `uses:` is either a local reference (`./...`), or `owner/repo[/path]@<40 hex>`, or a
     `docker://` image pinned by `@sha256:<64 hex>`. A tag or branch (`@v4`, `@main`) is mutable:
     whoever controls that ref controls what runs in this pipeline.
  2. A `run:` body (single-line or block scalar) never contains `${{` at all. The runner pastes an
     expression into the script text before the shell parses it, so a value an outsider can
     influence (a dispatch input, a branch name, any github.event field, and a step or job output
     derived from one) becomes shell syntax in a job that may hold secrets. Route the value through
     the step's `env:` block and read it as "$VAR". The rule covers comment lines inside the
     script too, because the substitution happens there as well. A `matrix.*` value or a secret is
     no exception: one rule with no allow-list is the one a reviewer can check at a glance.
  3. Every `actions/checkout` step sets `persist-credentials: false`, so the GITHUB_TOKEN is not
     left in .git/config for every later step (and every third-party action) to read. A step whose
     later steps really need git credentials (a `git fetch origin` on a private repository) says
     so on the same line: `persist-credentials: true # needs-git-credentials: <reason>`. An
     implicit default is a violation either way.

  It is a deliberately small parser (no YAML library, so it runs on a bare runner): it understands
  block scalars by indentation, ignores comment lines outside run bodies, and assumes the block
  style these workflows use (no flow mappings).

  Exits 1 and prints one `::error::` annotation per violation (file:line and the reason); exits 0
  with a one-line summary otherwise. A missing directory, or one with no workflow file, throws:
  a lint that checks nothing is not a pass.

.PARAMETER Path
  The directory to lint. Defaults to the .github/workflows folder of the repository this script
  sits in (two levels up from .github/actions/lint-workflows), so a local run needs no argument.
  The composite action always passes its `path` input instead.

.EXAMPLE
  pwsh ./.github/actions/lint-workflows/lint-workflows.ps1
  pwsh ./.github/actions/lint-workflows/lint-workflows.ps1 -Path .github/workflows
#>
[CmdletBinding()]
param(
    [string]$Path = (Join-Path $PSScriptRoot '../../workflows')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Path)) {
    throw "Workflow directory '$Path' does not exist."
}

$files = @(Get-ChildItem -LiteralPath $Path -Recurse -File |
        Where-Object { $_.Extension -in '.yml', '.yaml' } |
        Sort-Object FullName)
if ($files.Count -eq 0) {
    throw "No workflow files under ${Path}: a lint that checks nothing is not a pass."
}

$keyPattern = [regex]'^(?<indent>\s*)(?<dash>-\s+)?(?<key>[A-Za-z0-9_.-]+):(?:\s+(?<value>.*))?\s*$'
$shaPin = [regex]'^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(/[A-Za-z0-9_./-]+)?@[0-9a-f]{40}$'
$dockerPin = [regex]'^docker://[^@\s]+@sha256:[0-9a-f]{64}$'
$persistFalse = [regex]'^\s*persist-credentials:\s*false\s*(#.*)?$'
$persistJustified = [regex]'^\s*persist-credentials:\s*true\s*#\s*needs-git-credentials:\s*\S'

$violations = [System.Collections.Generic.List[string]]::new()
$usesChecked = 0
$runBodiesChecked = 0
$checkoutsChecked = 0

foreach ($file in $files) {
    $relative = [System.IO.Path]::GetRelativePath((Get-Location).Path, $file.FullName) -replace '\\', '/'
    $lines = [System.IO.File]::ReadAllLines($file.FullName)
    $stack = [System.Collections.Generic.List[object]]::new()
    $runKeyColumn = -1
    $stepStart = -1     # index of the line that opened the current list item (`- key: ...`)
    $stepDash = -1      # column of that item's dash

    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i].TrimEnd("`r")
        $lineNumber = $i + 1
        $indent = $line.Length - $line.TrimStart().Length

        # Inside a run: body, every line indented deeper than the `run` key (and every blank line)
        # belongs to the script.
        if ($runKeyColumn -ge 0) {
            if ([string]::IsNullOrWhiteSpace($line) -or $indent -gt $runKeyColumn) {
                if ($line.Contains('${{')) {
                    $violations.Add("${relative}:${lineNumber}: expression inside a run: body (pass it through env: and read the variable): $($line.Trim())")
                }
                continue
            }
            $runKeyColumn = -1
        }

        if ([string]::IsNullOrWhiteSpace($line) -or $line.TrimStart().StartsWith('#')) {
            continue
        }

        $match = $keyPattern.Match($line)
        if (-not $match.Success) {
            continue
        }

        $keyColumn = $match.Groups['indent'].Length + $match.Groups['dash'].Length
        $key = $match.Groups['key'].Value
        $value = $match.Groups['value'].Value

        if ($match.Groups['dash'].Success) {
            $stepStart = $i
            $stepDash = $match.Groups['indent'].Length
        }

        while ($stack.Count -gt 0 -and $stack[$stack.Count - 1].Column -ge $keyColumn) {
            $stack.RemoveAt($stack.Count - 1)
        }
        $parent = if ($stack.Count -gt 0) { $stack[$stack.Count - 1].Key } else { '' }
        $stack.Add([pscustomobject]@{ Column = $keyColumn; Key = $key })

        # Strip a trailing comment and surrounding quotes from a scalar value.
        $scalar = ($value -replace '\s+#.*$', '').Trim().Trim("'", '"')

        if ($key -eq 'uses') {
            $usesChecked++
            if (-not ($scalar.StartsWith('./') -or $shaPin.IsMatch($scalar) -or $dockerPin.IsMatch($scalar))) {
                $violations.Add("${relative}:${lineNumber}: uses: is not pinned to a 40-hex commit SHA (or a local ./ path): $scalar")
            }

            if ($scalar.StartsWith('actions/checkout@') -and $stepStart -ge 0) {
                $checkoutsChecked++
                # The step runs from the line that opened its list item to the next non-blank,
                # non-comment line indented at or left of that item's dash.
                $decided = $false
                for ($j = $stepStart; $j -lt $lines.Count; $j++) {
                    $candidate = $lines[$j].TrimEnd("`r")
                    if ($j -gt $stepStart -and -not [string]::IsNullOrWhiteSpace($candidate) -and
                        -not $candidate.TrimStart().StartsWith('#') -and
                        ($candidate.Length - $candidate.TrimStart().Length) -le $stepDash) {
                        break
                    }
                    if ($persistFalse.IsMatch($candidate) -or $persistJustified.IsMatch($candidate)) {
                        $decided = $true
                        break
                    }
                }
                if (-not $decided) {
                    $violations.Add("${relative}:${lineNumber}: actions/checkout without 'persist-credentials: false' (or 'persist-credentials: true # needs-git-credentials: <reason>')")
                }
            }
        }
        elseif ($key -eq 'run' -and $parent -ne 'outputs') {
            # A job's `outputs:` map can carry an output named `run`; that is an expression context,
            # not a script.
            $runBodiesChecked++
            if ($value.Contains('${{')) {
                $violations.Add("${relative}:${lineNumber}: expression inside a run: body (pass it through env: and read the variable): $($line.Trim())")
            }
            $runKeyColumn = $keyColumn
        }
    }
}

Write-Host "Checked $($files.Count) workflow files: $usesChecked uses: references, $runBodiesChecked run: bodies, $checkoutsChecked checkouts."
if ($violations.Count -gt 0) {
    foreach ($v in $violations) { Write-Host "::error::$v" }
    Write-Host "$($violations.Count) violation(s)."
    exit 1
}
Write-Host 'No violations.'
exit 0
