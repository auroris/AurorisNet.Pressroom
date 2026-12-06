#requires -Version 7.0
<#
Records the size and SHA-256 hash of files that changed after publishing, in the
publish directory's release-manifest.json. The release workflow runs it after it
signs the Pressroom binaries, because a signature changes a file's bytes.

Only the named files are updated, and each must be listed in the manifest
already, so the manifest still describes the payload that passed the publish
check.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PublishDirectory,
    # Paths relative to the publish directory. Wildcards are allowed.
    [Parameter(Mandatory = $true)][string[]]$Files
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$publishRoot = [IO.Path]::GetFullPath($PublishDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
$manifestPath = Join-Path $publishRoot 'release-manifest.json'
if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw 'The publish directory has no release-manifest.json.'
}

# JsonNode keeps every other value exactly as the publish check wrote it.
$manifest = [Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($manifestPath))
$entries = @{}
foreach ($entry in $manifest['files'].AsArray()) {
    $entries[$entry['path'].GetValue[string]()] = $entry
}

$updated = 0
foreach ($pattern in $Files) {
    $matched = @(Get-Item -Path (Join-Path $publishRoot $pattern) -ErrorAction SilentlyContinue | Where-Object { !$_.PSIsContainer })
    if ($matched.Count -eq 0) { throw "No published file matches $pattern." }
    foreach ($file in $matched) {
        $relative = [IO.Path]::GetRelativePath($publishRoot, $file.FullName).Replace('\', '/')
        if (!$entries.ContainsKey($relative)) { throw "The release manifest does not list $relative." }
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $entries[$relative]['bytes'] = [Text.Json.Nodes.JsonValue]::Create([long]$file.Length)
        $entries[$relative]['sha256'] = [Text.Json.Nodes.JsonValue]::Create([string]$hash)
        $updated++
        Write-Host "Recorded $relative ($($file.Length) bytes, $hash)."
    }
}

$options = [Text.Json.JsonSerializerOptions]::new()
$options.WriteIndented = $true
$options.Encoder = [Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
[IO.File]::WriteAllText($manifestPath, $manifest.ToJsonString($options), [Text.UTF8Encoding]::new($false))
Write-Host "Updated $updated entries in release-manifest.json."
