param(
    [string]$Destination = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PenAnnotationOverlay/Models')
)

$ErrorActionPreference = 'Stop'

$modelDirectory = [IO.Path]::GetFullPath($Destination)
$modelPath = Join-Path $modelDirectory 'ggml-base.bin'
$modelHash = '60ED5BC3DD14EEA856493D334349B405782DDCAF0028D4B5DF4088345FBA2EFE'
$modelUrl = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-base.bin'

if ((Test-Path -LiteralPath $modelPath -PathType Leaf) -and
    (Get-FileHash -LiteralPath $modelPath -Algorithm SHA256).Hash -eq $modelHash) {
    Write-Output "Voice model ready: $modelPath"
    return
}

[void](New-Item -ItemType Directory -Path $modelDirectory -Force)
$modelDownload = Join-Path $modelDirectory ("ggml-base-" + [Guid]::NewGuid().ToString('N') + '.download')
try {
    Invoke-WebRequest -Uri $modelUrl -OutFile $modelDownload -UseBasicParsing
    if ((Get-FileHash -LiteralPath $modelDownload -Algorithm SHA256).Hash -ne $modelHash) {
        throw 'The downloaded Whisper model did not match the expected SHA-256.'
    }
    Move-Item -LiteralPath $modelDownload -Destination $modelPath -Force
    Write-Output "Voice model ready: $modelPath"
} finally {
    if (Test-Path -LiteralPath $modelDownload -PathType Leaf) {
        Remove-Item -LiteralPath $modelDownload
    }
}
