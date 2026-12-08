#!/usr/bin/env bash
# Puts values from the AppHost's user secrets (Parameters:<name>) into the Key Vault the deployed
# app reads, the one place they live in Azure. Name the secrets to set; with none, every secret
# already in the vault is set again. With --check, sets nothing and says which differ.
#
#   ./set_vault_secrets.sh icloud-app-password     # after: dotnet user-secrets set ...
#   ./set_vault_secrets.sh --check
#
# Values go from the user secrets file to Azure through a private temporary file and are never
# printed. The app reads them as Key Vault references, which Azure Functions refetches only every
# 24 hours or when an app setting changes (a restart isn't enough), so after setting any this
# changes one, VAULT_SECRETS_SET, which restarts the app with the new values.
set -euo pipefail

prefix="${ANCELA_RESOURCE_PREFIX:?ANCELA_RESOURCE_PREFIX is not set}"
vault="$prefix-keyvault"
cd "$(dirname "$0")"

check=false
if [[ "${1:-}" == "--check" ]]; then
    check=true
    shift
fi

names=("$@")
if [[ ${#names[@]} -eq 0 ]]; then
    names=($(az keyvault secret list --vault-name "$vault" --query "[].name" -o tsv))
    if [[ ${#names[@]} -eq 0 ]]; then
        echo "$vault holds no secrets yet: name the ones to set." >&2
        exit 1
    fi
fi

secrets_json="$(dotnet user-secrets list --json --project Ancela.AppHost | sed '/^\/\/BEGIN$/d; /^\/\/END$/d')"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
chmod 700 "$work"

# Writes user secret Parameters:<name> to $work/value (no trailing newline); fails if it's unset.
local_value() {
    python3 -I -c '
import json, sys
values = json.loads(sys.stdin.read())
key = "Parameters:" + sys.argv[1]
if key not in values:
    sys.exit(f"{key} is not in user secrets")
open(sys.argv[2], "w").write(values[key])
' "$1" "$work/value" <<<"$secrets_json"
}

fingerprint() {
    shasum -a 256 | cut -d' ' -f1
}

failed=0
for name in "${names[@]}"; do
    if ! local_value "$name"; then
        failed=1
        continue
    fi
    if $check; then
        in_vault="$(az keyvault secret show --vault-name "$vault" --name "$name" --query value -o tsv 2>/dev/null | tr -d '\n' | fingerprint || true)"
        if [[ "$in_vault" == "$(tr -d '\n' <"$work/value" | fingerprint)" ]]; then
            echo "same:    $name"
        else
            echo "differs: $name"
            failed=1
        fi
    else
        az keyvault secret set --vault-name "$vault" --name "$name" --file "$work/value" --encoding utf-8 --output none
        echo "set: $name"
        set_any=1
    fi
    rm -f "$work/value"
done

if ! $check && [[ -n "${set_any:-}" ]]; then
    az functionapp config appsettings set -g "${ANCELA_RESOURCE_GROUP:?ANCELA_RESOURCE_GROUP is not set}" \
        -n "$prefix-flex" --settings "VAULT_SECRETS_SET=$(date -u +%Y-%m-%dT%H:%M:%SZ)" --output none
    echo "$prefix-flex restarted with the new values"
fi
exit $failed
