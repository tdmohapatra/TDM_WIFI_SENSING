# Regenerate gRPC stubs and fix package-relative imports.
$Root = $PSScriptRoot
Push-Location $Root
try {

Copy-Item "$Root\..\StarSensing.Core\Protos\star_sensing.proto" "$Root\protos\star_sensing.proto" -Force
& "$Root\venv\Scripts\python.exe" -m grpc_tools.protoc `
    -I"$Root\..\StarSensing.Core\Protos" `
    --python_out=./protos `
    --grpc_python_out=./protos `
    "$Root\..\StarSensing.Core\Protos\star_sensing.proto"

$grpcFile = Join-Path $Root "protos\star_sensing_pb2_grpc.py"
$content = Get-Content $grpcFile -Raw
$content = $content -replace 'import star_sensing_pb2 as star__sensing__pb2', 'from . import star_sensing_pb2 as star__sensing__pb2'
Set-Content $grpcFile $content -NoNewline

Write-Host "Proto stubs regenerated." -ForegroundColor Green
} finally {
    Pop-Location
}
