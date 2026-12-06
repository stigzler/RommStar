param (
    [string]$Config,
    [string]$VersionFile
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($VersionFile) -or -not (Test-Path $VersionFile)) {
    throw "versionIncrement: version file not found: '$VersionFile'. Check that SolutionDir is set."
}

# 1. ANTI-DOUBLE-INCREMENT LOCK (For WPF Two-Pass Compilation)
# WPF compiles the project twice per build; without this the version would bump twice.
# The marker records when *this script* last wrote the file. Comparing the two timestamps
# (rather than just the file's age) means a git checkout/pull/clone - which resets the
# file's mtime to "now" - is still recognised as a fresh increment, not a second pass.
$markerFile = Join-Path ([System.IO.Path]::GetTempPath()) ('rommstar-versionincrement-' + [Math]::Abs($VersionFile.GetHashCode()) + '.marker')

if ((Test-Path $VersionFile) -and (Test-Path $markerFile)) {
    $fileInfo = Get-Item $VersionFile
    $markerInfo = Get-Item $markerFile

    # Second pass: the script wrote the file itself, very recently, and nothing has touched it since.
    if (($fileInfo.LastWriteTime -le $markerInfo.LastWriteTime) -and
        (((Get-Date) - $markerInfo.LastWriteTime).TotalSeconds -lt 10)) {
        Write-Output (Get-Content $VersionFile -Raw).Trim()
        exit 0
    }
}

# 2. NORMAL INCREMENT LOGIC
$currentVersion = (Get-Content $VersionFile -Raw).Trim()

if ($currentVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "versionIncrement: malformed version '$currentVersion' in $VersionFile. Expected Major.Minor.Patch.Build."
}

$parts = $currentVersion.Split('.')
$major = [int]$parts[0]
$minor = [int]$parts[1]
$patch = [int]$parts[2]
$build = [int]$parts[3]

# Increment based on the Visual Studio Configuration
switch ($Config) {
    "Major"   { $major++; $minor=0; $patch=0; $build=0 }
    "Release" { $minor++; $patch=0; $build=0 }
    "Patch"   { $patch++; $build=0 }
    "Debug"   { $build++ }
    default   { throw "versionIncrement: unknown configuration '$Config'. Expected Debug, Release, Patch or Major." }
}

$newVersion = "$major.$minor.$patch.$build"

# Save it back to the text file (ASCII, no trailing newline so -Raw round-trips cleanly)
Set-Content -Path $VersionFile -Value $newVersion -Encoding Ascii -NoNewline
# Written after the version file so its timestamp is >= the version file's (see lock above).
Set-Content -Path $markerFile -Value $newVersion -Encoding Ascii -NoNewline

# Output it for MSBuild to catch
Write-Output $newVersion