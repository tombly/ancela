#!/usr/bin/env bash
# Deploys the Flex Consumption trial app (flex/main.bicep), then its code as a zip. Signs in with
# your az login; no publishing passwords. Keeps the app's queue functions as they are (off until
# ./flex/cutover.sh flex), so a redeploy never starts or stops it taking messages.
#
#   ./flex/deploy.sh          # infrastructure and code
#   ./flex/deploy.sh --code   # code only
set -euo pipefail

prefix="${ANCELA_RESOURCE_PREFIX:?ANCELA_RESOURCE_PREFIX is not set}"
group="${ANCELA_RESOURCE_GROUP:?ANCELA_RESOURCE_GROUP is not set}"
app="$prefix-flex"
cd "$(dirname "$0")/.."

if [[ "${1:-}" != "--code" ]]; then
    enabled=false
    if [[ "$(az functionapp config appsettings list -g "$group" -n "$app" \
        --query "[?name=='AzureWebJobs.ChatQueueProcessor.Disabled'].value | [0]" -o tsv 2>/dev/null)" == "false" ]]; then
        enabled=true
    fi
    echo "Deploying $app (queue functions enabled: $enabled)..."
    az deployment group create -g "$group" --name "flex-trial" --template-file flex/main.bicep \
        --parameters prefix="$prefix" queueFunctionsEnabled="$enabled" --output none
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
echo "Publishing Ancela.FunctionApp..."
dotnet publish Ancela.FunctionApp/Ancela.FunctionApp.csproj -c Release -o "$work/publish" --nologo -v quiet
(cd "$work/publish" && zip -qr "$work/app.zip" .)
echo "Uploading $(du -h "$work/app.zip" | cut -f1) to $app..."
az functionapp deployment source config-zip -g "$group" -n "$app" --src "$work/app.zip" --output none
echo "Deployed. Webhook: https://$(az functionapp show -g "$group" -n "$app" --query properties.defaultHostName -o tsv)/api/IncomingSms"
