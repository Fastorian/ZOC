$files = @(
    'publish\ZOC.exe',
    'publish\ZOC-Setup.exe'
)
$lines = foreach ($file in $files) {
    $path = Join-Path $PSScriptRoot $file
    $hash = (Get-FileHash $path -Algorithm SHA256).Hash
    $name = Split-Path $path -Leaf
    $size = (Get-Item $path).Length
    [string]::Format(
        [Globalization.CultureInfo]::InvariantCulture,
        '{0}  {1}  ({2:N0} bytes)',
        $hash,
        $name,
        $size)
}
[IO.File]::WriteAllText(
    (Join-Path $PSScriptRoot 'publish\SHA256SUMS.txt'),
    ($lines -join "`r`n") + "`r`n",
    [Text.Encoding]::ASCII)
$lines
