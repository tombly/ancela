#!/usr/bin/env bash
# Moves Ancela between the container app (Aspire) and the Flex trial app (flex/deploy.sh).
# Both share the Service Bus queues, so only one may take messages at a time: one taking them
# alongside the other would answer two texts at once (see ChatQueueProcessor). Each move switches
# the old side's queue functions off before the new side's go on; in between, messages wait in
# the queues. Twilio's number is pointed at the new side's webhook (either webhook only queues).
#
#   ./flex/cutover.sh status
#   ./flex/cutover.sh flex        # to the Flex app
#   ./flex/cutover.sh container   # back to the container app
#
# The container side is switched with app settings an `aspire deploy` doesn't know about, so a
# deploy while on Flex switches the container's queue functions back on: run this again after one.
set -euo pipefail

prefix="${ANCELA_RESOURCE_PREFIX:?ANCELA_RESOURCE_PREFIX is not set}"
group="${ANCELA_RESOURCE_GROUP:?ANCELA_RESOURCE_GROUP is not set}"
container="$prefix-functionapp"
flex="$prefix-flex"
cd "$(dirname "$0")/.."

functions=(ChatQueueProcessor ReminderQueueProcessor StandingRuleQueueProcessor ScheduledTaskQueueProcessor)

container_url() {
    echo "https://$(az containerapp show -g "$group" -n "$container" --query properties.configuration.ingress.fqdn -o tsv)/api/IncomingSms"
}

flex_url() {
    echo "https://$(az functionapp show -g "$group" -n "$flex" --query properties.defaultHostName -o tsv)/api/IncomingSms"
}

# Twilio's credentials and number come from the AppHost's user secrets and are never printed.
twilio() {
    dotnet user-secrets list --json --project Ancela.AppHost | sed '/^\/\/BEGIN$/d; /^\/\/END$/d' |
        python3 -I -c '
import base64, json, sys, urllib.parse, urllib.request
values = json.loads(sys.stdin.read())
sid, token = values["Parameters:twilio-account-sid"], values["Parameters:twilio-auth-token"]
number = values["Parameters:twilio-phone-number"]
auth = {"Authorization": "Basic " + base64.b64encode(f"{sid}:{token}".encode()).decode()}
base = f"https://api.twilio.com/2010-04-01/Accounts/{sid}/IncomingPhoneNumbers"
query = urllib.parse.urlencode({"PhoneNumber": number})
found = json.load(urllib.request.urlopen(urllib.request.Request(f"{base}.json?{query}", headers=auth)))
(phone,) = found["incoming_phone_numbers"]
if sys.argv[1] == "get":
    print(phone["sms_url"])
else:
    body = urllib.parse.urlencode({"SmsUrl": sys.argv[2], "SmsMethod": "POST"}).encode()
    phone_sid = phone["sid"]
    updated = json.load(urllib.request.urlopen(urllib.request.Request(f"{base}/{phone_sid}.json", data=body, headers=auth)))
    print(updated["sms_url"])
' "$@"
}

container_queues() {
    local state=$1 settings=()
    if [[ $state == off ]]; then
        for f in "${functions[@]}"; do settings+=("AzureWebJobs.$f.Disabled=true"); done
        az containerapp update -g "$group" -n "$container" --set-env-vars "${settings[@]}" --output none
    else
        for f in "${functions[@]}"; do settings+=("AzureWebJobs.$f.Disabled"); done
        az containerapp update -g "$group" -n "$container" --remove-env-vars "${settings[@]}" --output none
    fi
    # Until the new revision is ready, the old one still takes messages.
    local revision
    revision="$(az containerapp show -g "$group" -n "$container" --query properties.latestRevisionName -o tsv)"
    until [[ "$(az containerapp show -g "$group" -n "$container" --query properties.latestReadyRevisionName -o tsv)" == "$revision" ]]; do
        sleep 10
    done
    echo "container queue functions $state ($revision)"
}

flex_queues() {
    local state=$1 disabled=true settings=()
    [[ $state == on ]] && disabled=false
    for f in "${functions[@]}"; do settings+=("AzureWebJobs.$f.Disabled=$disabled"); done
    az functionapp config appsettings set -g "$group" -n "$flex" --settings "${settings[@]}" --output none
    echo "flex queue functions $state"
}

status() {
    local disabled
    disabled="$(az containerapp show -g "$group" -n "$container" \
        --query "properties.template.containers[0].env[?name=='AzureWebJobs.ChatQueueProcessor.Disabled'].value | [0]" -o tsv)"
    echo "container queue functions: $([[ $disabled == true ]] && echo off || echo on)"
    disabled="$(az functionapp config appsettings list -g "$group" -n "$flex" \
        --query "[?name=='AzureWebJobs.ChatQueueProcessor.Disabled'].value | [0]" -o tsv 2>/dev/null || echo none)"
    echo "flex queue functions:      $([[ $disabled == false ]] && echo on || echo off)"
    echo "Twilio webhook:            $(twilio get)"
}

case "${1:-}" in
    status)
        status
        ;;
    flex)
        container_queues off
        flex_queues on
        echo "Twilio webhook now $(twilio set "$(flex_url)")"
        ;;
    container)
        flex_queues off
        container_queues on
        echo "Twilio webhook now $(twilio set "$(container_url)")"
        ;;
    *)
        echo "usage: $0 status|flex|container" >&2
        exit 2
        ;;
esac
