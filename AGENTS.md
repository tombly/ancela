# AGENTS.md

This file provides guidance for AI coding agents working on the Ancela project.

## Project Overview

Ancela is an experimental, **single-owner** AI assistant that users interact with over
SMS. It connects to real-world services (calendar, email, contacts, budget, the web) and
adds limited autonomy (reminders, standing rules, scheduled tasks). It's built with:

- **.NET 10** with C# 13
- **Aspire** to run it locally (emulators for Cosmos, storage and Service Bus)
- **Azure Functions** (isolated worker model, v4), deployed on a **Flex Consumption** plan with **Bicep** (`infra/`)
- **Azure Cosmos DB** for data storage
- **Azure Service Bus** for the message queues
- **Semantic Kernel** for AI/LLM orchestration
- **OpenAI (`gpt-6-luna`)** for the conversational model, on the **Responses API** (`ChatModel`, since 2026-11): Semantic Kernel's `IChatClient` adapter over the OpenAI SDK's `ResponsesClient`, so Semantic Kernel still calls the tools through the kernel and its filters. Semantic Kernel's own connector uses `/v1/chat/completions`, where OpenAI rejects function tools with reasoning on, so until then Ancela ran with reasoning off; it still does (`ChatModel.Effort`, `None`): V2 step 3 found no measurable gain from low or medium, on the live tests or on the DMARC task with real 152-character Graph ids (plans/V2.md), and raising it is now that one value. Every request sets `store: false` and passes the reasoning between one reply's tool calls as encrypted content. `IncludeDetailedErrors` must stay on: without it Microsoft.Extensions.AI hands the model "function failed" for a tool that throws, so the guard's denial (show the call, ask) never reaches it, and in V2 step 3 a held reply went to "Bob" rather than his address. The .NET SDKs mark the Responses types for evaluation (`OPENAI001`), though the API itself is not. The model name is in `AppHost.cs` and `ChatModel.Name`; change both together. `AgentTodoTests.DeleteTodo_WhenUserMarksTaskComplete` is the canary for a model swap: `gpt-5.4-mini` read "you can remove it" as a statement.
- **Twilio** for SMS, **iCloud** (email over IMAP and SMTP; calendar and contacts over CalDAV and CardDAV; Microsoft 365, through Microsoft Graph, until 2026-11-11), **YNAB** (budget),
  **Tavily** (web search), the **internet registries** (RDAP, for IP lookups), and **reMarkable**
  (owner-only document upload)

See `README.md` for the product overview, security/trust model, and setup. This file
focuses on internals for working in the code.

## Project Structure

```
Ancela/
├── Ancela.AppHost/          # Aspire orchestration for local runs (emulators, user secrets)
├── Ancela.FunctionApp/      # Azure Functions: HTTP triggers + Service Bus queue processors
├── Ancela.Agent/            # Core agent logic, Semantic Kernel orchestration, plugins, services
├── Ancela.Agent.Tests/      # xUnit unit tests
├── Ancela.Cli/              # Read-only Spectre.Console TUI for auditing Cosmos + TOTP enrollment
├── Ancela.McpServer/        # Local stdio MCP server exposing read-only Ancela data to Claude Desktop
├── Ancela.ServiceDefaults/  # Shared service configuration (telemetry, health, resilience)
├── infra/                   # Every Azure resource (main.bicep), the deploy (deploy.sh), and reply timings
└── Ancela.slnx              # Solution file
```

## Build & Run Commands

```bash
# Build the solution
dotnet build

# Run locally with Aspire (launches all services + dashboard)
dotnet run --project Ancela.AppHost

# Run tests
dotnet test

# Deploy to Azure (see README for the first deploy): ANCELA_RESOURCE_PREFIX and
# ANCELA_RESOURCE_GROUP set, and az login. --what-if previews, --code deploys only the code.
./infra/deploy.sh
```

## Code Style & Conventions

- Use **file-scoped namespaces**
- Use **primary constructors** for dependency injection
- Use **raw string literals** (`"""`) for multi-line strings
- Prefer **async/await** patterns throughout
- Use **nullable reference types** (enabled project-wide)
- Follow standard C# naming conventions (PascalCase for public members, _camelCase for private fields)
- Use **4 spaces for indentation** (enforced via .editorconfig)
- If an interface has a single implementation, include the interface definition at the top of the implementation file.

## Key Components

### Ancela.AppHost
- `AppHost.cs` - Ancela run locally: storage, Service Bus queues (`chat-messages`, `reminders`, `standing-rules`, `scheduled-tasks`) and Cosmos as emulators, OpenAI, and the Functions project, with secrets and settings from user secrets as parameters (one `settings` list of variable and secret name, mirrored by `secrets` in `infra/main.bicep`). It refuses to publish: Aspire deployed Ancela as a container app until 2026-12-06, and can't deploy Functions to Flex.

### Ancela.FunctionApp
- `Program.cs` - Function app startup and DI (registers the Service Bus client and the agent module).
- `LoggingDefaults.cs` - The log levels: Information, with HttpClient at Warning (its request lines carry URLs, some built from what a tool read) and ASP.NET Core at Warning (eight lines per HTTP request, half a webhook call's logs, which a flood of forged calls would be billed by), the Azure SDKs at Warning (about 25 lines of MSAL and token requests each time the managed identity fetched a token, three lines in four of the app's own on 2026-12-08), and nothing to the console: the Functions host keeps every line a function logs, and the console's copy doubled the logs (the host builder adds a console logger itself, so it is filtered off). The logs are kept in Log Analytics, so no log line may carry a message's text or tool data; `ChatQueueProcessor` logs a message's ID.
- `IncomingSms.cs` - HTTP trigger for Twilio webhooks; enqueues the message to the `chat-messages` Service Bus queue.
- `ChatQueueProcessor.cs` - `ServiceBusTrigger` on `chat-messages`; routes to `ChatInterceptor`. Messages are handled one at a time (`maxConcurrentCalls: 1` in `host.json`, with one instance at most, `maximumInstanceCount: 1` in `infra/main.bicep`): a message is saved to history only after it is answered, so one handled alongside another can't see it — a phone that sent a link as its own text got two blind replies. `MessageOrderingTests` pins the setting. On `ModelOutOfFundsException` it answers the sender and completes the message instead of retrying into the dead-letter queue. Each message (`ChatQueueMessage`, in `Ancela.Agent/Services`) carries an `Id`, which the processor makes the correlation ID for everything done to answer it (`CorrelationContext.Use`; `New()` then keeps it), and a `Channel`. An `Sms` reply is texted. A `Cli` reply (from `ancela chat`) is recorded as an outbound audit entry under that ID instead, where the CLI reads it: the CLI is for when texts can't reach the phone, and a text would arrive later as a duplicate. The queue trusts its senders' `UserPhoneNumber`, so it has two: the Twilio webhook (signature-checked) and the owner's Entra account (Service Bus Data Sender on this queue). An `IncomingMessage` HTTP trigger once let anyone with its function key post as any number; it was removed on 2026-10-23, when `ancela chat` made it redundant. Don't add a sender without its own proof of who is sending.
- `ReminderQueueProcessor.cs` / `StandingRuleQueueProcessor.cs` / `ScheduledTaskQueueProcessor.cs` - `ServiceBusTrigger` processors that run the due reminder / autonomous evaluation / scheduled task. Each text they send is also recorded with `OutboundLog`, so `ancela chat` can show what arrived while the phone was out of reach.

### Ancela.Agent
- `Agent.cs` - Core orchestration: builds a kernel per request via `IKernelFactory`, advertises the profile-allowed functions to the model, and runs `Chat`, `Onboard`, `EvaluateStandingRule`, and `PerformScheduledTask`. The Chat prompt has the model number any list the user may act on, in the tool's order, so a later "read #3" or "trash 2 and 4" can be matched back by looking again: the next message sees only the reply, not the ids. Email lists were bullets until 2026-12-07 (`AnEmailList_IsNumbered_AndANumberLaterMeansThatEmail`: 0 of 9 numbered before, 9 of 9 after).
- `ChatInterceptor.cs` - Handles session/access commands before the model sees them: `hello ancela`, `goodbye ancela`, and owner-only `invite`/`revoke` and `grant`/`ungrant` (with required TOTP step-up). Invite-only registration. `grant <number> <grants…> <code>` sets what another user may do (`ToolGrant`, saved on their profile); it is a command only with a number first, since "Grant" is also a name, and changes nothing unless every word is a grant.
- `AuditFilter.cs` - `IFunctionInvocationFilter` that audit-logs every kernel function invocation.
- `AutonomousToolGuardFilter.cs` - `IFunctionInvocationFilter` that hard-denies any function call outside the profile's allow-list (and, for anyone but the owner, any function their grants don't name: `kernel.Data["grants"]`), as defense-in-depth. It also enforces the one restriction that applies in Chat: once a message has read email, calendar, the web or to-dos, facts and project entries another user saved (`UntrustedContentLog` in `kernel.Data["untrustedContent"]`), sending and instructions are switched off for the rest of that message. The denial repeats the call's arguments and tells the model to show them and ask the user to confirm (the confirming message sees only the reply, and a reply that named "Bob" without his address got "Bob" sent as the address), and `Agent` adds a note to that reply in history, with each held call and its arguments (`UntrustedContentLog.HeldCalls`), so the confirming message sends without reading again — without the note it re-reads the email to check, and the send is switched off again. The call is in the note because a reply or forward names its email by id, which the reply to the user doesn't show: without it, the confirming message listed the emails again to find the id, and `reply_to_email` and `forward_email` went out in 2 of 24 attempts (2026-12-07; 12 of 12 with it). In an autonomous run it records whether each `read_email`/`read_attachment` of an email worked, and refuses `mark_email_read` and `trash_email` on an email not read, or read with an error, so "trash the reports after processing them" can't trash one whose attachment failed, and that report stays unread. A read that names something the email doesn't have (`NotInEmailException`, such as an attachment name the model guessed before `read_email` gave it the real one) reads nothing, so it doesn't count as a failure; `check_anomalies` counts those refusals (`UnreadEmailDenialMarker`). And it holds every call to a tool the user confirms call by call (`[Tool(Confirm = true)]`; only `create_calendar_event`), in any message: the call runs only if the reply before this message held it, matched argument by argument in parameter order with empty and default arguments left out, and only once (`ConfirmationLog`). `Agent` keeps each reply's held calls on its history entry (`heldCalls`) and gives the next message the last reply's (`kernel.Data["confirmations"]`), and the note in history names them. Any other call gets a result, not an error, telling the model to show the call and ask (`AwaitingConfirmationMarker`), so `check_anomalies` counts it neither as a refusal nor as a tool error; a changed detail ("make it 4") is a new call and is shown again.
- `DependencyModule.cs` - Service registration for the agent module. The chat service is `ChatModel.Create`, wrapped in `CreditAwareChatCompletionService`.

#### Services (`Services/` folder)
- `UserService.cs` - User profiles / access state in Cosmos (replaces the old session service).
- `HistoryService.cs` - Per-user conversation history in Cosmos.
- `OwnerService.cs` - Identifies the owner (by `OWNER_PHONE_NUMBER`).
- `TotpService.cs` - RFC 6238 owner step-up verification (`OWNER_TOTP_SECRET`).
- `SmsService.cs` - Twilio SMS integration. `SmsText.ForSending` drops markdown's marks and keeps the words (`**bold**`, `*italic*`, `` `code` ``, headings, `*` bullets, `[text](url)`), since a text shows them as they are and half the replies from 2026-12-05 to 12-07 had `**bold**`; makes typographic punctuation and the degree sign plain (’ “ ” – — … ° and the like); and caps a body at 1600 characters: one character outside the SMS alphabet sends the whole text in UCS-2, 67 characters a segment instead of 153, and the model's punctuation did that to 74 of 109 texts in the 30 days to 2026-12-05 (a 963-character reply went as 15 segments and took 34 s to arrive).
- `MessageTimings.cs` - Where one chat message's time went: `ChatQueueProcessor` logs one line per message (queue wait, prepare, model time and requests, tool time and calls, save, send, other, total, and whether it was a new process's first message), with no text. `ModelRequestTiming`, a pipeline policy on the OpenAI client (`Program.cs`), times each model request; `AuditFilter` adds each tool call. It follows the message's async flow, like `CorrelationContext`.
- `MediaService.cs` - Handling of inbound MMS media.
- `AuditService.cs` - Cosmos-backed audit log (`IAuditLog` / `CosmosAuditLog`).
- `OutboundLog.cs` - Records a message Ancela sent a user as an `outbound` audit entry (`Plugin` = channel `sms`/`cli`, `Function` = kind, `Result` = the text): every `ancela chat` reply and every reminder, scheduled task and standing-rule alert. Chat replies by SMS aren't recorded; history holds them.
- `ModelAvailability.cs` - Out-of-credit circuit breaker (in-memory; the app runs on one instance at most). Open, model calls short-circuit with `ModelOutOfFundsException` and one call is let through every 5 minutes to detect a top-up. Also holds `OutOfFundsMessages`, the reply copy.
- `CreditAlertService.cs` - Texts the owner once per outage when OpenAI reports an empty balance (`insufficient_quota`). Classifies the exception; needs only Twilio, so it works when the model does not. It matches the marker in the exception chain's messages and in the raw body of Semantic Kernel's `HttpOperationException` or, on the Responses API, the OpenAI SDK's `ClientResultException`, which arrives unwrapped.
- `ChatModel.cs` - The conversational model on the Responses API (see Project Overview): `Create(OpenAIClient)` builds Semantic Kernel's chat service over it, used by `DependencyModule` and `AgentTestBase` alike, and `RequestOptions` is what every request sets (`ChatModelTests`).
- `CreditAwareChatCompletionService.cs` - `IChatCompletionService` decorator that trips and reads the breaker. The single chokepoint: `Agent` is the only consumer, so chat, onboarding, standing rules and scheduled tasks are all covered here.

#### Semantic Kernel (`SemanticKernel/` folder)
- `KernelFactory.cs` - Builds a fresh `Kernel` per request for a given `KernelProfile` (`Chat`, `Onboarding`, `StandingRule`, `ScheduledTask`), loads plugins, and attaches the invocation filters. Onboarding loads only `RegistrationPlugin`.
- `ToolAttribute.cs` - `[Tool]`, declared on every `[KernelFunction]` beside its description: the grant that gives it to another user (`ToolGrant`; none means the owner's alone, `Always` every registered user's), the autonomous profiles it runs in (`Autonomy`), the outside text its result carries (`Reads`), the outside text that switches it off for the rest of a message (`OffAfter`), whether it reads or changes one email (`OneEmail`), and whether the user confirms each call first (`Confirm`). The defaults are the owner's alone, Chat only, reads nothing outside; `SecurityTests.EveryLoadedFunction_DeclaresItsPolicy` fails for a loaded tool without one. Grants as of 2026-11-02 (`GrantTests` pins them): `todos`, `knowledge`, `projects` (read and add), `budget`, `calendar`, `contacts`, `web` (search, fetch, forecast, `lookup_ip`), `reminders`, `automation` (standing rules and scheduled tasks); never email, sends, calendar writes, the reMarkable, health, diagnostics, the network, or changing and deleting shared data.
- `KernelProfilePolicy.cs` - **Single source of truth** for which functions each profile and each user may use, read once (by reflection) from the `[Tool]` declarations. Autonomous profiles (`StandingRule`, `ScheduledTask`) are default-deny allow-lists; `Chat`/`Onboarding` are unrestricted. `MayUse`: the owner may use every tool, anyone else what their grants name; a guest's autonomous run gets both the profile's allow-list and their grants. Consumed both when advertising functions to the model and by `AutonomousToolGuardFilter`. Also answers the untrusted-content rules (`UntrustedSourceOf`, `SwitchedOffBy`): sends and instructions go off after any outside text, `web_fetch` after mail or calendar but not after a search. And `NeedsSuccessfulRead`: `mark_email_read` and `trash_email`, the only changes `ScheduledTask` allows, may change only an email the same run read with no read of it failing.
- `KernelData.cs` - Reads what `Agent` puts in `kernel.Data` for plugins: `UserTimeZone`, the user's time zone or UTC. The server runs in UTC, so a plugin that names a day or a time (an email PDF's Sent line, a to-do's days left) needs it. Also `UntrustedContent` (the message's `UntrustedContentLog`) and `ReadTextBy`, which a read of shared data calls with each item's author: text by anyone but the owner and the reader counts as `UntrustedSource.OtherUsers`, since a guest with a grant could save a to-do that reads as an instruction. `get_todos`, `get_knowledge`, `list_projects` and `get_project` call it; the author is read from Cosmos but left out of what the model sees (`[System.Text.Json.Serialization.JsonIgnore]`, since Cosmos uses Newtonsoft).

#### Plugins (`SemanticKernel/Plugins/` folder)
Each plugin pairs a `*Plugin` class (kernel functions) with a client/store/service for I/O.
- `MemoryPlugin/` - To-dos and knowledge (shared memory) in Cosmos. `get_todos` shows links as `(link)` unless `includeLinks` is set: a to-do keeps the whole link, but listing a ~600-character event link made every "what's on my list?" several texts longer (and `SmsService` cuts a reply off at 1600 characters). A to-do can have a due date (`save_todo`'s dueDate, `set_todo_due_date`), a plain date stored as "yyyy-MM-dd". Ancela never reminds about it: `get_todos` lists dated to-dos first with `DaysUntilDue` in the user's calendar (Agent sets `userTimeZone` on the standing-rule and scheduled-task kernels too), so a scheduled briefing can warn when one is close. A deadline is a failsafe, and a reminder on the day would come too late. `get_knowledge`'s description says saved facts are not in Current context: since saved instructions were listed there (PR #26), the model took that block for everything saved and told the user a fact wasn't saved without calling `get_knowledge`. On `gpt-6-luna`, "who is my doctor?" went to `get_contacts` alone (0/5), found nothing and said so; `get_knowledge`'s description now says what kind of facts it holds and to check it before saying Ancela doesn't know something, and `get_contacts`'s says remembered facts about people aren't there (10/10).
- `ProjectsPlugin/` - Projects: longer-lived workspaces with notes and categorized entries.
- `ICloudPlugin/` - Calendar, email (owner-only) and contacts, all the owner's iCloud account since 2026-11-11 (V2 step 5). They were Microsoft 365's, through Microsoft Graph, before, when the plugin was `GraphPlugin`; audit entries from then carry that name. Email goes through `IMailClient` (`ImapMailClient`, IMAP and SMTP), the calendar through `ICalendarClient` (`CalDavCalendarClient`) and the contacts through `IContactsClient` (`CardDavContactsClient`); the owner uses only the iCloud calendar shared with them. Both DAV clients use `ICloudDav`: the mail's iCloud address and app-specific password over Basic auth, the account's home found once (current-user-principal, then the home set), and any answer other than a multistatus a failure. `CalDavCalendarClient` reads every calendar of events, one shared with the owner too (Reminders' to-do list and the scheduling inbox and outbox are left out by type: a REPORT on the outbox is a 403), asks iCloud for the events with an occurrence in the range and expands repeating ones itself with Ical.Net, because iCloud's own expand left out an occurrence moved into the range (2026-11-11); a cancelled occurrence is left out, and times come back on the user's clock (`IsAllDay` for a date-only event). The calendar tools take the user's time zone from the kernel, since the model gives `create_calendar_event` times on the user's clock (Graph's creation used the server's, UTC). A new event goes on the calendar shared with the owner, the one they use (`CalendarForNewEvents`; their own if none is shared, refused if two are), written in UTC; everyone it is shared with sees it. `create_calendar_event`'s description says so, that Ancela can't change or remove an event, and to add only an event asked for: asked "Can you add new calendar events?" with other talk in history, the model added one to find out, a to-do from history or a "Test event", 8 runs in 8 (2026-12-25; 0 in 8 after). Each event also waits for the user to confirm it (`Confirm`, in the guard). `CardDavContactsClient` reads every vCard (3.0) each call and gives every number with its label (`ContactModel.Phones`: Apple's own labels such as mobile and home, or one the owner typed), since 13 of the owner's 53 contacts had only a home or other number; a name search matches the start of the name, first name or last name, as Graph's did. Mail is sent only from `ICLOUD_FROM_ADDRESS`, the owner's own domain on iCloud, never from the iCloud address Ancela signs in with (the owner's rule): unset, or an iCloud address, sending is refused rather than falling back (`ImapMailClient.SendingAddress`), and `check_services` reports `icloud-mail` degraded. `ImapMailClient` keeps one IMAP connection to imap.mail.me.com, used one call at a time and opened again when iCloud has closed it, and signs in with the name part of `ICLOUD_USERNAME` (the iCloud Mail address; IMAP refuses an Apple Account email at another domain), falling back to the whole address; SMTP takes the whole address. iCloud has no MOVE or SPECIAL-USE extension (probed 2026-11-05): Sent Messages and Deleted Messages are found by their LIST attributes, else by name, and a move is MailKit's copy, `\Deleted` and UID EXPUNGE, which only UIDPLUS limits to the one email, so it refuses without either. An email's id is its folder's key and IMAP UID (`inbox-4821`, `old-receipts-12`, `ImapSearch.EmailId`), a few characters where Graph's were 152, which the model copied wrong one DMARC run in four; a folder renumbered since it was listed (UIDVALIDITY) refuses old ids. Every folder can be read since 2026-12-05 (`list_mail_folders` gives each with its total and unread counts; Inbox, Sent and Deleted are the three iCloud marks, keyed inbox, sent and deleted). `get_recent_emails` returns at most the 50 newest matching emails, and says what it covered: the folder's total and unread counts, how many emails match (`Matching`), what it searched for in words, and a note when it showed only the newest of more. It takes each part of a search as its own option (folder, from, to, subject, text, since, before, unreadOnly; `EmailSearch`), all of them applying together, as IMAP SEARCH (`ImapSearch.Query`), because one free-text search invited misuse: asked for the last hour's mail on 2026-12-05, the model searched for the words "newest emails" and found none. A name in from or to also matches the addresses of the owner's contacts with that name, each word starting a word of the contact's name (`ICloudPlugin.AddressesOf`): the owner's mail app shows a contact's name, and "Anything from <a contact>?" missed a contact whose emails give another name (in the tests, Sam Lee writing as "Jordan Lee"). Listings name each sender as the contacts do (`FromNameInEmail` keeps the email's own name), and a contacts failure is reported in the note rather than hidden. Times are on the user's clock, and `since` and `before` take it ('yyyy-MM-ddTHH:mm'); IMAP compares only days, so the window is widened a day for SEARCH and applied exactly afterwards (`ImapSearch.InWindow`). A time window was left out from 2026-10 until then, because the model narrowed searches unasked; it came back because without one "the last hour" had no answer, and it reports the emails it leaves out (`OutsideWindow`): asked for yesterday's DMARC reports, the model took them to have arrived yesterday, and reports about a day arrive the morning after. A listing gives only each body's first 255 characters, so `read_email` returns one email in full: the body as text (an HTML-only body converted, `ImapMailClient.HtmlText`), tidied and cut at 20,000 characters with `Truncated` set (`MailText`), plus the names of its attachments. Reading uses BODY.PEEK, so it doesn't mark an email read; a file part counts as an attachment unless it is a picture the body shows (an image with a Content-ID), since report senders don't always mark files as attachments. `read_attachment` reads one by that name as text (`AttachmentText`): a text file as it is, a .gz unpacked, a .zip's text files one after another, together at most 20,000 characters with `Truncated` set. It refuses PDFs, images and Office files rather than hand the model noise (a .docx is a zip, so only a file named .zip is opened as one), and unpacks only as much as it reads. A report sent as a file has nothing in the body: Google's DMARC report emails have no body at all. `mark_email_read` marks one read or unread, and `trash_email` moves one to Deleted Messages (never a permanent delete), where `get_recent_emails` can still read it. Both results name the email by subject and sender (`MailText.Changed`), so the audit log, which records results, shows which email was changed: the move gives the email a new id. That is also why `trash_email`'s description says to do anything else to an email first: an email trashed while unread shows as unread in Deleted Messages, and once it's moved, the id the model has no longer works. Marking it keeps the id, and the move keeps the flag (`ICloudMailLiveTests`). `move_email` moves one to any folder (Archive to archive it) and gives its new id, which UIDPLUS returns; `flag_email` sets or clears the flag, and listings show `IsFlagged` (`flaggedOnly` finds them). Both are Chat only, as are `reply_to_email` and `forward_email`, sends that the guard switches off after outside text like `send_email`. They are built as a mail app builds them (`MailComposer`): a reply goes to the Reply-To or sender (with `replyAll`, copied to the rest but never the owner's own addresses), threads with In-Reply-To and References, quotes the email and marks it answered; a forward carries the email's text, HTML, the pictures the HTML shows and its attachments, under the user's note. Neither passes the email through the model, which writes only the reply or the note. A sent email is also appended to Sent Messages: iCloud's SMTP server keeps no copy. `RenderEmailAsEpubAsync` (for `send_email_to_remarkable`) makes the email an EPUB (`EmailEpub`, with AngleSharp), which the tablet reflows, so Ancela needs no PDF renderer (Graph converted emails to PDFs in a OneDrive folder until 2026-11): a header (subject as the title; From, Sent in the user's time zone, To, Cc, attachment names), then the body with its styles, scripts, hidden preview text and tracking pixels removed, its layout tables made one column, only http(s) and mailto links kept, and an allowlist of elements, since XHTML must be well-formed XML (Outlook's `o:p` isn't). The stylesheet is the one the owner chose on the tablet (2026-11-15): body 78% with line-height 1, the title at 1, and the title and header left-aligned (the reader justifies text, which stretched a short title). Pictures are files in the book (PNG, JPEG, GIF, WebP; never SVG; 10 MB each, 50 MB in all), and `ImagesMissing` counts only wanted ones left out, after hidden parts are gone. Embedded pictures always go in; linked ones only when the owner says yes, because downloading them tells the sender the email was opened (`EmailImages`): without `includeLinkedImages`, an email with linked images is not sent and the result tells the model to ask. `LinkedImageFetcher` downloads them: https only, connections only to public addresses (resolved in its `ConnectCallback`, so redirects too), PNG/JPEG/GIF up to 1 MB; 1×1 tracking pixels are never fetched. `save_email_to_onedrive` was removed on 2026-11-02; where saved emails go, if anywhere, is to be revisited (V2).
- `InstructionsPlugin/` - `remember_instruction` / `forget_instruction`: per-user instructions for how Ancela behaves with that user (a persona, what to call them, a lasting preference). Saved on the user's profile in `users` and listed in the Chat prompt's Current context on every message (`Agent.BuildInstructionsContext`), after history so the cached prefix is unchanged. Capped at 10 × 300 characters; line breaks are collapsed so one can't start a bullet that reads like a rule. Chat only: not in either autonomous allow-list, and switched off after an untrusted read, because a planted instruction would outlive the message that read it.
- `YnabPlugin/` - YNAB budget/account/transaction reads. `YnabClient` gets the plan ID from the plan list and looks names up through the accounts/categories/payees endpoints. Don't use the extension package's `GetPlanDetailAsync`: the plan detail is a full export (10.5 MB on 2026-10-19), and fetching it before every call made a cold call take 11-12 s, so the self-check's 8 s YNAB probe always timed out.
- `WebPlugin/` - `web_search` (Tavily) and `web_fetch`. `web_fetch` throws when Tavily can't read a page, which it reports with a 200 and the reason under `failed_results`; it used to return "", so a failed fetch looked like a page with no text.
- `WeatherPlugin/` - `get_forecast`: today's labelled daytime high and nighttime low from the National Weather Service (api.weather.gov; free, no key, US only). Place names resolve through Open-Meteo's geocoder first because NWS takes coordinates only. Exists because reading a high out of `web_search` snippets does not work — an unlabelled "63° 37°" got reported as a 35°F high on 2026-10-11. **NWS returns 403 without an identifying `User-Agent`.** Allowed in both autonomous profiles; unlike `web_fetch` it reads one fixed API rather than a model-chosen URL.
- `IpLookupPlugin/` - `lookup_ip`: who holds an IP address, from the internet registries over RDAP (free, no key). `RdapClient` always asks ARIN, which redirects an address it doesn't hold to the registry that does (RIPE, APNIC, LACNIC, AFRINIC, and from LACNIC on to Brazil's registro.br), and connects over IPv4 only: LACNIC's IPv6 address didn't answer (2026-10-26), and .NET tries a host's addresses one at a time, so those lookups hung until the 100-second timeout. The registries disagree on where the holder goes (ARIN names a registrant; APNIC often gives only a description such as "China Telecom"; AFRINIC only contacts), so it returns the network's name, range and country, its description lines and its contacts, and the model reads them. It is a registry lookup and not reverse DNS on purpose: a PTR query goes to the address holder's own DNS server, so the addresses the model chose to look up after reading mail could signal what it read to an outsider. Allowed in `ScheduledTask`; an untrusted read (as the web), since the holder writes the record.
- `SmsPlugin/` - `send_sms` (owner-only).
- `ReminderPlugin/` - One-time SMS reminders (store + scheduler).
- `StandingRulePlugin/` - Recurring conditions evaluated on a timer (store + scheduler).
- `ScheduledTaskPlugin/` - Recurring actions on a clock schedule (store + scheduler).
- `RegistrationPlugin/` - User onboarding (`register_user`).
- `RemarkablePlugin/` - `send_to_remarkable` (owner-only); renders text to PDF with QuestPDF and uploads via `Remarkable.Api.Client`. Requires `REMARKABLE_DEVICE_TOKEN` (obtained one-time via `rmpair`). `send_email_to_remarkable` (owner-only) sends a whole email by id as an EPUB (`RenderEmailAsEpubAsync`, asking first about linked images; `SendEpubAsync`, the library's `UploadEpubAsync`, from 0.3.0), without passing through the model. `get_recent_emails` has only each body's first 255 characters (`bodyPreview`), so two emails sent with `send_to_remarkable` on 2026-10-18 arrived as a title and one line each.
- `DiagnosticsPlugin/` - Owner-only, on-demand self-check ("how are you?"): `check_services` probes every external dependency (Cosmos, Service Bus dead-letter queues, Twilio, iCloud mail, calendar and contacts, YNAB, Tavily, Google Health, reMarkable, UniFi); `check_anomalies` scans the audit container and applies deterministic thresholds (`AnomalyEvaluator`) for unknown senders, failed TOTP step-ups, guard denials, high search/SMS/email volume, and tool errors.

### infra/ (deploying to Azure)
Ancela runs on Azure Functions Flex Consumption (since 2026-12-05; a container app Aspire deployed before, retired 2026-12-06). `main.bicep` is every resource in the group: the app (`<prefix>-flex`, its name from the trial), its plan, the user-assigned identity it signs in with (`<prefix>-identity-functionapp`), storage, Service Bus and its queues, Cosmos (the database and containers are `configure_cosmos.sh`'s), the Key Vault, and the Log Analytics workspace. It kept the names, properties and role assignment ids Aspire gave the resources it had made, so it deployed over them unchanged; `identity-roles.bicep` is a module because a role assignment's id is made from the identity's principal id, known only once it exists. `deploy.sh` deploys it with `az login` (making the deployer a Key Vault Secrets Officer), then the code as a zip (`--code` for only the code, `--what-if` to preview). The app reads every secret as a Key Vault reference (`keyVaultReferenceIdentity`), and its logs go to Log Analytics (`FunctionAppLogs`) with no Application Insights, which would record tool-built URLs. The workspace is capped at 0.5 GB a day: the webhook refuses a call without Twilio's signature in about 0.2 s, but logs each, and logs are billed by the gigabyte, so a flood would otherwise cost by the day (about 4 KB a call before ASP.NET Core's lines were cut; 35 GB a day at 100 calls a second). With the cap, compute (one instance) and executions bound a flood to roughly $10 a day; while it lasts, Twilio's real calls may time out, and Twilio doesn't retry them.

`maximumInstanceCount: 1` keeps one message at a time (see `ChatQueueProcessor`), and there is no always-ready instance: Flex runs HTTP triggers and each Service Bus trigger on their own instances, so a text after a quiet spell waits for two cold starts in turn (the webhook's host, about 4 s, then the queue processor's, 5-10 s). The owner found that fine (2026-12-06); an always-ready instance would cost about $26 a month. Flex rebuilt a different URL from the one Twilio signs, so `IncomingSms` checks the signature against `TWILIO_WEBHOOK_URL`. `reply_times.sh` lines up each reply's Twilio timestamps (received, handed the reply, delivered, segments) with the function logs (webhook, the processor's timing line) and cold starts; the container app's 30 days to 2026-12-05 for comparison: 32 replies, median 7 s, p90 16 s.

### Ancela.Cli
Spectre.Console TUI for auditing the deployed Cosmos data and minting the owner TOTP secret. Commands: `ping`, `list`, `show` (browse containers), `enroll` (generate `OWNER_TOTP_SECRET` + QR), and `chat`.

`chat` (`Chat/`) talks to Ancela when SMS can't reach the owner (a plane, a dead spot). It never writes to Cosmos: it sends a `Cli` `ChatQueueMessage` to the `chat-messages` queue as the owner (`ANCELA_OWNER_PHONE_NUMBER`; the agent number comes from `ANCELA_AGENT_PHONE_NUMBER` or the one value in `users`), then polls the audit log for that message's ID (`ChatFeed.ForMessageAsync`), printing each tool call as it finishes and stopping at the outbound reply. Between messages it shows outbound `sms` entries newer than `~/.ancela/chat-state.json` (texted meanwhile). The input is RadLine (Spectre's line editor), drawn Claude Code–style: the window is cleared (not the scrollback), and each prompt is a rule, the input line, a rule and a hint, removed after Enter so the message shows in the conversation. That relies on RadLine giving each input line exactly one row (it scrolls a long line sideways) and leaving the cursor on the row below the last, so `ClearInputArea` steps up lines + 1. RadLine treats an Enter that arrives in the same burst as other keys as a new line (a paste), so a scripted test of the chat must pause before each Enter. It needs the Azure Service Bus Data Sender role on that queue (README, "Chat from the terminal"); the namespace has local auth off. Every CLI command signs in with `CliCredential`, a `DefaultAzureCredential` that skips managed and workload identity: the managed-identity probe of 169.254.169.254 timed out on plane Wi-Fi (2026-10-23), and a one-line `chat` took 3m18s for an 8-second reply, or the probe failed without falling back to `az login`.

### Ancela.McpServer
A local stdio MCP server (`ancela-mcp`) that lets Claude Desktop read Ancela's data. Reuses
`IMemoryClient` from `Ancela.Agent`, authenticating to Cosmos with `DefaultAzureCredential`
(the same `az login` chain as the CLI).

- `Program.cs` - Host startup. **All logging goes to stderr** — stdout is the JSON-RPC channel and
  the default console logger would corrupt every response.
- `MemoryTools.cs` - The tools: `get_todos` and `get_knowledge`, both read-only. Returns `TodoView`
  / `KnowledgeView` projections that drop the soft-delete marker and, for knowledge, the
  contributor's phone number.
- `AncelaEnvironment.cs` - Config from environment variables (`ANCELA_COSMOS_ENDPOINT` or
  `ANCELA_RESOURCE_PREFIX`, plus `ANCELA_AGENT_PHONE_NUMBER` — the Cosmos partition key), because
  Claude Desktop launches the server as a bare subprocess.

**This is a second door into the data.** It queries Cosmos directly, so it does *not* inherit
`KernelProfilePolicy` or `AutonomousToolGuardFilter`, which only govern calls routed through the
kernel. Keep the tool set narrow and justified on its own terms; `McpToolSurfaceTests` pins it.

Install (re-run after changing the server):
```bash
dotnet publish Ancela.McpServer -c Release -o ~/.ancela/mcp
```
Then register it in `~/Library/Application Support/Claude/claude_desktop_config.json` under
`mcpServers`, pointing `command` at `~/.ancela/mcp/ancela-mcp` and setting `env` with
`ANCELA_COSMOS_ENDPOINT`, `ANCELA_AGENT_PHONE_NUMBER`, and a `PATH` that includes
`/opt/homebrew/bin` — a GUI-launched process does not inherit the shell PATH, and
`DefaultAzureCredential` shells out to `az`. Restart Claude Desktop to pick up changes.

### Ancela.Agent.Tests
xUnit tests covering agent capabilities and security: `AgentTodoTests`, `AgentKnowledgeTests`, `AgentICloudTests`, `AgentProjectsTests`, `AgentMediaTests`, `ChatInterceptorTests`, `SecurityTests`, `TotpServiceTests`, `MediaServiceTests`, `ScheduleCalculatorTests`, `UnifiClientTests`, `ModelCreditBreakerTests`, `McpToolSurfaceTests`, `AuditFilterTests`, `WeatherClientTests`, `EmailImagesTests`, `EmailEpubTests` (an email as an EPUB: well-formed whatever its HTML, nothing active kept, pictures as files), `EmailSearchTests`, `InstructionsPluginTests`, `AgentInstructionsTests`, `MessageOrderingTests`, `TodoLinkTests`, `TodoDueDateTests`, `CliChatTests`, `EmptyResultFilterTests`, `ToolArgumentFilterTests` (a JSON argument reaches an enum parameter), `TavilyClientTests`, `RemarkablePluginTests`, `LinkedImageFetcherTests`, `ReadEmailTests`, `ReadAttachmentTests`, `IpLookupTests`, `ImapMailTests` (iCloud email ids, search as IMAP SEARCH, HTML as text, which parts are attachments), `MailComposerTests` (a reply's recipients, threading and quote; a forward's note, headers, pictures and attachments), `CalDavCalendarTests` (which occurrences fall in a range, moved and cancelled ones, all-day events, a new event's iCalendar text), `CardDavContactsTests` (an iCloud vCard as a contact with labelled numbers, the name search), `ConfirmationTests` (a confirm-first call is held until the reply before held it, then made once; a changed call is held again; argument order and defaults don't matter), `GrantTests` (which tools each grant gives, the guard applying grants, and other users' saved text counting as outside text), `LoggingTests` (logs carry no message text or tool data: the app logged at Trace until 2026-11, where Semantic Kernel writes each tool call's arguments and result, and the logs are kept in Log Analytics; nothing goes to the console), `AgentNoDataTests` (base class: `AgentTestBase`, whose kernels run the real `ToolArgumentFilter`, `AutonomousToolGuardFilter` and `EmptyResultFilter` on the model as production builds it, `ChatModel`; `LiveTestUsage` reads `ANCELA_TEST_REASONING` to try another effort and `ANCELA_TEST_USAGE_LOG` to record each request's tokens and time, with no message text; use `SendEveryTimeAsync` for something a reply must never say, since `SendUntilAsync` stops at the first pass). Integration-trait live diagnostics: `UnifiLiveTests`, `GoogleHealthLiveTests`, `ICloudMailLiveTests` (the iCloud account in user secrets: each test appends its own email to the Inbox, nothing sent, and afterwards deletes only it, for good; sending from and to the owner's domain address only with `ANCELA_LIVE_SEND=1`), `ICloudCalendarContactsLiveTests` (reads the calendars and contacts, printing counts; only with `ANCELA_LIVE_SEND=1`, since it goes on the shared calendar, adds an event without an alert and deletes it, found by its token in the event text, since iCloud answers a SUMMARY text-match with nothing), and `WeatherLiveTests` and `IpLookupLiveTests` (the only ones needing no API key).

## Dependencies & Packages

Versions are centralized in `Directory.Packages.props`. Key packages:
- `Microsoft.Azure.Functions.Worker.*` - Azure Functions isolated worker
- `Aspire.Hosting.*` / `Aspire.Microsoft.Azure.Cosmos` - Aspire orchestration + Cosmos integration
- `Aspire.OpenAI` - Aspire OpenAI integration
- `Microsoft.SemanticKernel` - AI orchestration framework
- `Twilio` - SMS messaging SDK
- `Spectre.Console.Cli` - CLI/TUI (Ancela.Cli)

## Configuration

### Local Development
User secrets are set in `Ancela.AppHost` (see README for the full list), e.g.:
```bash
dotnet user-secrets set Parameters:openai-api-key      "..."
dotnet user-secrets set Parameters:twilio-account-sid  "..."
dotnet user-secrets set Parameters:icloud-app-password "..."
dotnet user-secrets set Parameters:ynab-access-token   "..."   # optional
```
Owner step-up uses `OWNER_TOTP_SECRET` (from `ancela enroll`); resource naming uses the
`ANCELA_RESOURCE_PREFIX` / `ANCELA_RESOURCE_GROUP` environment variables.

### Azure Deployment
- Deployed, every secret lives only in the Key Vault: `set_vault_secrets.sh <name>…` copies
  values from the AppHost's user secrets (never printing them), then changes an app setting
  (`VAULT_SECRETS_SET`), since Functions refetches Key Vault references only every 24 hours or
  when a setting changes, and a restart doesn't. `--check` compares the vault with user secrets
  by fingerprint. Before 2026-12, values were Aspire parameters, held in user secrets, the deploy
  cache and the container app's own secrets, and a value changed in one place drifted from the
  others.
- Cosmos DB uses role-based access; run `./configure_cosmos.sh` after the first deploy to grant
  the role and create the database + containers.

## Cosmos DB Data Model

Single database (`anceladb`). All containers partition on `/agentPhoneNumber` (one value per
instance):
- **users** - User profiles, access state, saved instructions and grants
- **todos** - To-do items (shared)
- **knowledge** - Knowledge entries (shared)
- **projects** - Projects and their entries (shared)
- **history** - Conversation history (per-user; filtered by `userPhoneNumber`). A reply that held calls for the user to confirm keeps them (`heldCalls`)
- **reminders** - One-time reminders (per-user)
- **standing_rules** - Standing rules (per-user)
- **scheduled_tasks** - Scheduled tasks (per-user)
- **audit** - Audit log of function invocations and session events; entries expire after 90 days (the container's default TTL, set in `configure_cosmos.sh`)

## Important Patterns

### Semantic Kernel Integration
- `IKernelFactory.Create(profile)` builds a fresh `Kernel` per request with its own `Kernel.Data` (per-request `agentPhoneNumber` / `userPhoneNumber`), so identity is never shared across concurrent invocations.
- The model only ever sees the functions allowed by `KernelProfilePolicy` for the active profile (and, for anyone but the owner, only those their grants name) — advertised via `FunctionChoiceBehavior.Auto(functions:)`. A guest's Chat prompt says what they were granted, and its active-projects list (shown only with the `projects` grant, or to the owner) leaves out projects another user created.
- Four `IFunctionInvocationFilter`s run on every kernel, outermost first: `ToolArgumentFilter` (hands each tool its arguments as text, as the chat-completions connector did: on the Responses API they arrive as JSON values, and Semantic Kernel can't convert a JSON string to an enum, so from 2026-11-05 every `get_recent_emails` call that named its folder failed), `AuditFilter` (logging), `AutonomousToolGuardFilter` (hard-deny backstop matching the same policy) and `EmptyResultFilter` (below). They are registered in DI, and `new Kernel(_sp, plugins)` attaches them itself; adding them to `FunctionInvocationFilters` as well runs each twice (until 2026-10, every audit entry was written twice).
- Context is passed via `kernel.Data[]`.
- **A tool tells a failure apart from finding nothing, and Ancela never reports one as the other.** A failure throws; never catch it and return an empty result (Semantic Kernel gives the model "Error: …"). A lookup that finds nothing returns null or an empty list, not a record of nulls or zeros. `EmptyResultFilter` then replaces a null, blank or empty result with an explicit "worked and found nothing; not an error". On 2026-10-20 a sleep summary of all-null fields, for a night the watch hadn't synced, was reported as "Google Health still appears disconnected". Watch for APIs that answer 200 for a failure (Tavily's `/extract` puts it under `failed_results`), and ones that leave out a day with nothing recorded (Google Health returns no roll-up point; a point with an omitted value is a real zero).

### Tool design: small tools the model combines
Ancela's tools are small, general reads and actions, and the model combines them to answer a request. A new kind of request should usually need no new tool. "Every morning, summarize yesterday's DMARC reports, then trash them" is a scheduled task over `get_recent_emails` (find the reports), `read_email` (list their attachments), `read_attachment` (unpack the XML), `lookup_ip` (who holds each rejected address), and `mark_email_read` and `trash_email` (clear them away); there is no DMARC code. Each of those tools also serves other requests, such as a bank's CSV export or the address in a sign-in alert. A tool built for one request costs a PR and a deploy for every request after it.

The model can do the combining: `AgentICloudTests.DmarcSummary_CombinesTheEmailAndIpTools_ThenTrashesTheReports` chains all six on `gpt-6-luna` with reasoning off, marking each report read before the move changes its id, and `DmarcSummary_LeavesAReportItCouldNotRead` leaves a report whose attachment failed, each 5 out of 5 (2026-10-28). Most of the model's mistakes in this repo's history came from a tool that hid something, not from combining tools badly: `get_recent_emails` gave it a 255-character preview, `web_fetch` returned "" when it failed, and a sleep summary of nulls read as a disconnection. The fix was to make the tool honest about what it returns (the failure-vs-nothing rule above), not to make it narrower.

Build a tool for one purpose only for one of these reasons, and say which in its comments:
- **The model measurably fails at the combination.** `get_forecast` exists because reading a high out of `web_search` snippets reported 35°F for a 63°F day. Show the failure with a live test before building around it.
- **A general tool would be too powerful for the trust model.** `web_fetch` takes any URL, so it is left out of autonomous runs and switched off after mail. `lookup_ip` asks the registries rather than doing a reverse DNS lookup, because a PTR query reaches a server the address's holder runs.
- **The content should move without passing through the model.** `send_email_to_remarkable` takes an email's id and moves the email, as an EPUB, in code. Moving something as it is needs no reading: when the model passed the text itself, two emails reached the tablet as a title and one line each (2026-10-18). Transforming content (a summary, a flowchart from steps) has to go through the model, which is why `read_email` exists.

Keep each result plain and labelled, so the model has nothing to infer: `get_forecast` marks which number is the high, and `read_attachment` says what it didn't read and why.

### Session & Message Flow
1. Twilio webhook → `IncomingSms` enqueues to the `chat-messages` Service Bus queue and returns immediately.
2. `ChatQueueProcessor` dequeues → `ChatInterceptor`:
   - `hello ancela` → registers the owner, or onboards an already-invited user (others are silently dropped — invite-only).
   - owner `invite <number> <totp>` / `revoke <number> <totp>` / `grant <number> <grants…> <totp>` / `ungrant …` → access management, gated by required TOTP step-up (fail-closed).
   - `goodbye ancela` → removes the account.
   - anything else → `Agent.Chat` (or `Agent.Onboard` if the profile is pending a name).
3. Autonomous work runs from the reminder / standing-rule / scheduled-task Service Bus queues via their processors, using the restricted kernel profiles.

## Testing Guidelines

- Use xUnit. Mock external services (Cosmos, Twilio, OpenAI/iCloud/YNAB) — see `AgentTestBase`.
- Security-relevant behavior (profile allow-lists, grants, TOTP) has dedicated tests (`SecurityTests`, `GrantTests`, `TotpServiceTests`, `ChatInterceptorTests`) — keep them passing when touching those paths.

## Common Tasks

### Adding a New Semantic Kernel Plugin
1. Check that the request can't be met by combining tools that exist, and prefer a general read or action to one built for the request (see Tool design above).
2. Create a folder under `Ancela.Agent/SemanticKernel/Plugins/` with a `*Plugin` class (`[KernelFunction]` + `[Description]`) and a client/store for I/O.
3. Register the plugin and its client/store in `DependencyModule.cs`.
4. Inject the plugin into `KernelFactory` and add it to the relevant profile branch(es) in `Create`.
5. Declare each function with `[Tool]`: which grant gives it to another user (none keeps it the owner's; anything that sends, deletes or touches email stays the owner's), which autonomous profiles may run it (none by default), what outside text its result carries (`Reads`), and what outside text switches it off (`OffAfter`, for anything that sends). A read of shared data calls `KernelData.ReadTextBy` with each item's author. Update `GrantTests` if a grant changes.
6. Update the system prompt in `Agent.cs` if needed, and add tests.

### Adding a Capability to an Existing Plugin
1. Add a `[KernelFunction]` method to the plugin class.
2. Declare it with `[Tool]` (step 5 above).
3. Update the system prompt in `Agent.cs` if needed, and add tests in `Ancela.Agent.Tests/`.

### Modifying Infrastructure
1. Add the resource to `infra/main.bicep` (and its role, if the app uses it, to `identity-roles.bicep`), and to `AppHost.cs` if it needs an emulator or a setting locally.
2. `./infra/deploy.sh --what-if`, then `./infra/deploy.sh`.
