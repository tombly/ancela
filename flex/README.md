# Flex Consumption trial

A trial, from 2026-12, of running Ancela's Functions app on an Azure Functions Flex Consumption
plan instead of the container app Aspire deploys (V2 step 6). The container costs about $13 a
month plus $5 for its registry, mostly to stay running. On Flex, Ancela's whole month of work
fits in the free grant, but the app scales to zero, so a text after a quiet spell waits for a
cold start. The trial measures that wait, and the bill.

Aspire can't deploy Functions to Flex (it deploys them as Container Apps, and Flex takes a zip),
so this folder is the trial's own deploy path. It creates no secrets and no identities: the Flex
app uses the container app's managed identity and reads every secret from the Key Vault, the one
place they live (see the README's "Deploy to Azure").

## What's here

- `main.bicep`: the Flex plan and app (2 GB instances, at most one instance, no always-ready
  instance), the blob container its zip is deployed to, and its logs to the Log Analytics
  workspace (`FunctionAppLogs`), with no Application Insights.
- `deploy.sh`: deploys `main.bicep`, then the code as a zip, with your `az login`.
  `--code` deploys only the code.
- `cutover.sh`: `status`, `flex` and `container`. Only one side may take messages: both share
  the Service Bus queues, and two taking them would answer two texts at once.
- `reply_times.sh`: where each reply's time went, from Twilio taking the text in to the reply
  being delivered: Twilio's timestamps and segment counts, the webhook and the processor's timing
  line (`MessageTimings`: queue wait, prepare, model, tools, save, send) from either host's logs,
  and Flex cold starts. Times and counts only, never a message's text.

## Running the trial

```bash
./flex/reply_times.sh 30            # the container's baseline (Twilio's times; its logs have no timing line)
./flex/deploy.sh                    # queue functions start off: the app takes no messages
./flex/cutover.sh flex              # container queues off, Flex queues on, Twilio to Flex
./flex/cutover.sh status
./flex/reply_times.sh 30 <the cutover time, e.g. 2026-12-06T18:00:00Z>
./flex/cutover.sh container         # to go back
```

`cutover.sh flex` switches the container's queue functions off with app settings Aspire doesn't
know about, so an `aspire deploy` during the trial switches them back on and both sides take
messages. Run `./flex/cutover.sh flex` again after one.

A changed secret (`set_vault_secrets.sh`) reaches the Flex app within 24 hours, or at once when
any app setting changes: `az functionapp restart` doesn't refetch Key Vault references.

## Ending it

Back on the container: `./flex/cutover.sh container`, then delete the Flex app, its plan, the
`flex-deployments` blob container and the `logs-to-workspace` diagnostic setting.

Staying on Flex: the container app and its registry can go, along with `cutover.sh`, and the
AppHost's Functions resource would need replacing (Aspire would still deploy the container app).
