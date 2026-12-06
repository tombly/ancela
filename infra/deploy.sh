#!/usr/bin/env bash
# Deploys Ancela to Azure: infra/main.bicep (every resource, in ANCELA_RESOURCE_GROUP), then the
# Functions app's code as a zip. Signs in with your az login, which it makes a Key Vault Secrets
# Officer; no publishing passwords, and no secret values (the app reads them from the vault).
#
#   ./infra/deploy.sh            # infrastructure and code
#   ./infra/deploy.sh --code     # code only
#   ./infra/deploy.sh --what-if  # what a deploy would change in Azure; changes nothing
set -euo pipefail

prefix="${ANCELA_RESOURCE_PREFIX:?ANCELA_RESOURCE_PREFIX is not set}"
group="${ANCELA_RESOURCE_GROUP:?ANCELA_RESOURCE_GROUP is not set}"
app="$prefix-flex"
cd "$(dirname "$0")/.."

infrastructure() {
    local command=$1
    az deployment group "$command" -g "$group" --name ancela --template-file infra/main.bicep \
        --parameters prefix="$prefix" deployerPrincipalId="$(az ad signed-in-user show --query id -o tsv)" \
        "${@:2}"
}

case "${1:-}" in
    --what-if)
        infrastructure what-if
        exit
        ;;
    --code)
        ;;
    "")
        echo "Deploying $group..."
        infrastructure create --output none
        ;;
    *)
        echo "usage: $0 [--code|--what-if]" >&2
        exit 2
        ;;
esac

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
echo "Publishing Ancela.FunctionApp..."
dotnet publish Ancela.FunctionApp/Ancela.FunctionApp.csproj -c Release -o "$work/publish" --nologo -v quiet
(cd "$work/publish" && zip -qr "$work/app.zip" .)
echo "Uploading $(du -h "$work/app.zip" | cut -f1) to $app..."
az functionapp deployment source config-zip -g "$group" -n "$app" --src "$work/app.zip" --output none
echo "Deployed. Twilio's number calls: https://$(az functionapp show -g "$group" -n "$app" --query properties.defaultHostName -o tsv)/api/IncomingSms"
