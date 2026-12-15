# chatwoot-classifier

## Why this exists

[Chatwoot](https://www.chatwoot.com/) is an open-source customer support platform that gathers conversations from channels such as WhatsApp into one inbox for support agents.

The need was simple: export the support conversations from Chatwoot so they could be analyzed and categorized. The goal was to see what customers contact support about: how many contacts are bugs, questions, requests, complaints or compliments, and what each one is about.

This command-line app was built for that analysis. It is not a live integration: it pulls past conversations for a chosen period, so the support history can be analyzed after the fact. Because the conversations contain personal data, it masks that data before any text is sent to an AI model for classification.

## What it does

The app runs in four steps, one command each:

1. **extract**: fetches the conversations and messages of a period from the Chatwoot API and stores them in PostgreSQL.
2. **mask**: replaces personal data in the messages with placeholders (`[CLIENTE]`, `[CPF]`, `[TELEFONE]`...).
3. **classify**: sends the masked text to OpenAI, which returns a category and a subject for each conversation.
4. **export**: writes the result to an Excel spreadsheet.

Possible categories (stored in Portuguese, as the support team uses them):

| Category | Meaning |
|---|---|
| **Dúvida** | Question: the customer wants to know how something works. |
| **Bug** | Something that should work does not. |
| **Solicitação** | Request: the customer asks for an action or a change, with nothing broken. |
| **Reclamação** | Complaint about service, support, price or delays. |
| **Elogio** | Explicit, specific compliment. |

## How it works

```
Chatwoot API ──extract──▶ Postgres (original text)
                              │
                            mask
                              ▼
                          Postgres (masked text) ──PII check──▶ OpenAI ──classify──▶ Postgres
                                                                                        │
                                                                                      export
                                                                                        ▼
                                                                            exports/*.xlsx
```

Every step can be run again without duplicating data. Running extract twice for the same period updates what changed and brings in new messages.

### 1. extract

- Fetches the conversations created between `--from` and `--to`, in this computer's time zone, with `--to` included.
- Filters by the inboxes in `Chatwoot:InboxIds`. An empty list means all inboxes.
- Stores incoming and outgoing messages. Media is not downloaded.
- If a message's text changed in Chatwoot, its masked text is cleared so the next `mask` redoes it.
- Each run is recorded in the `extraction_runs` table.

### 2. mask

Replaces personal data, in this order:

| Data | Placeholder |
|---|---|
| Email | `[EMAIL]` |
| URL and domain | `[URL]` |
| Company or product name (`Masking:CompanyNames`) | `[NOME_EMPRESA]` |
| Customer name | `[CLIENTE]` |
| Agent name | `[AGENTE]` |
| CNPJ, CPF, RG (Brazilian company and personal IDs) | `[CNPJ]`, `[CPF]`, `[RG]` |
| Card number | `[CARTAO]` |
| Phone number | `[TELEFONE]` |
| CEP (Brazilian postal code) | `[CEP]` |
| Numbers with 6 or more digits | `[NUMERO]` |

- Names come from Chatwoot itself: the conversation's contact, message senders, and WhatsApp group participants. Matching ignores case and accents.
- The original text stays in the database. The masked text goes to a separate column.
- Only messages not yet masked are processed. With `--force`, all of them are redone, for example after changing `CompanyNames`.

### 3. classify

- Builds the conversation as `CLIENTE:` and `AGENTE:` lines, using masked text only. Private notes and system messages are left out.
- Before sending, checks again for leftover personal data. If any is found, the conversation is **not sent** and gets the status `pii_check_failed`.
- OpenAI receives the instructions in [Prompts/system-prompt.txt](src/ChatwootClassifier/Prompts/system-prompt.txt) and returns JSON with `category`, `confidence` (0 to 1), `subject` (in Portuguese) and `justification`.
- Requests use `store: false`, so OpenAI does not keep the conversation.
- The subject and justification are masked again before being saved.
- Only these conversations are classified: those with no classification, with an error, blocked by the PII check, or with new activity since the last classification. With `--force`, all of them.
- Key, quota or model errors stop the run at once, instead of failing every conversation.

Classification statuses:

| Status | Meaning |
|---|---|
| `ok` | Classified. |
| `skipped` | No message from the customer. |
| `pii_check_failed` | Possible personal data left: not sent to the AI. |
| `error` | The OpenAI call failed (the code is in `error_message`). |

The prompt is a text file, so it can be edited without recompiling. After changing it, run `classify --force` to reclassify everything.

### 4. export

- Writes `exports/classification_YYYYMMDD_HHMMSS.xlsx` with every conversation in the period, including those not classified yet (status `not_classified`).
- Columns: `conversation_id`, `created_at`, `inbox_id`, `status`, `category`, `confidence`, `subject`, `error_message`, `contact`, `agents`.
- `--from` and `--to` are optional and filter by the conversation's creation date.

> **Warning:** the `contact` and `agents` columns contain customer and agent names. Treat the spreadsheet as sensitive data and keep it out of synced or shared folders.

## Requirements

- .NET SDK 10 (version pinned in [global.json](global.json))
- Docker, for PostgreSQL 18
- A Chatwoot API access token (from the user's profile in Chatwoot)
- An OpenAI API key, ideally one used only for this project

## Setup

### 1. Database

Copy `.env.example` to `.env` and change the password:

```powershell
Copy-Item .env.example .env
```

Start Postgres. The port is bound to `127.0.0.1`, so the database is not reachable from the network:

```powershell
docker compose up -d
```

### 2. Secrets

Secrets never go into `appsettings.json`. They live in .NET user-secrets:

```powershell
dotnet user-secrets set "ConnectionStrings:Default" "Host=localhost;Port=5432;Database=chatwoot_classifier;Username=classifier;Password=<password from .env>" --project src/ChatwootClassifier
```

```powershell
dotnet user-secrets set "Chatwoot:ApiToken" "<Chatwoot token>" --project src/ChatwootClassifier
```

```powershell
dotnet user-secrets set "OpenAI:ApiKey" "<OpenAI key>" --project src/ChatwootClassifier
```

Environment variables also work, with the `CWC_` prefix and `__` instead of `:`, for example `CWC_OpenAI__ApiKey`.

### 3. Local settings

Create `src/ChatwootClassifier/appsettings.development.json`. This file is git-ignored and is always loaded on top of `appsettings.json`:

```json
{
  "Chatwoot": {
    "BaseUrl": "https://chatwoot.example.com",
    "AccountId": 1,
    "InboxIds": []
  },
  "Masking": {
    "CompanyNames": ["Acme", "Acme Systems"]
  }
}
```

| Key | Purpose |
|---|---|
| `Chatwoot:BaseUrl` | Chatwoot address. Must be `https`. |
| `Chatwoot:AccountId` | Chatwoot account id. |
| `Chatwoot:InboxIds` | Inboxes to extract. Empty = all. |
| `Masking:CompanyNames` | Company and product names, replaced by `[NOME_EMPRESA]`. |
| `OpenAI:Model` | Model to use (default `gpt-5-mini`). |
| `OpenAI:ReasoningEffort` | Model reasoning effort (default `low`). |
| `OpenAI:SystemPromptFile` | Prompt path, relative to the executable's folder or absolute. |
| `Classification:MaxCustomerMessages` | Maximum customer messages sent per conversation (default 30). |
| `Classification:MaxTranscriptChars` | Maximum text length sent per conversation (default 12000). |
| `Export:OutputDirectory` | Spreadsheet folder (default `exports`). |

### 4. Create the tables

```powershell
dotnet tool restore
```

```powershell
dotnet ef database update --project src/ChatwootClassifier
```

## Usage

Run every command from the repository root, with the database running.

**Extract a period:**
```powershell
dotnet run --project src/ChatwootClassifier -- extract --from 2026-11-01 --to 2026-11-30
```

**Mask:**
```powershell
dotnet run --project src/ChatwootClassifier -- mask
```

**See how many conversations would go to the AI, without sending anything:**
```powershell
dotnet run --project src/ChatwootClassifier -- classify --dry-run
```

**Classify:**
```powershell
dotnet run --project src/ChatwootClassifier -- classify
```

**Export:**
```powershell
dotnet run --project src/ChatwootClassifier -- export --from 2026-11-01 --to 2026-11-30
```

### Whole process at once

Change the dates on the first line. The block stops at the first step that fails:

```powershell
$from = "2026-11-01"; $to = "2026-11-30"
$app = "src/ChatwootClassifier"
dotnet build $app -v q
if ($LASTEXITCODE -eq 0) { dotnet run --project $app --no-build -- extract --from $from --to $to }
if ($LASTEXITCODE -eq 0) { dotnet run --project $app --no-build -- mask }
if ($LASTEXITCODE -eq 0) { dotnet run --project $app --no-build -- classify }
if ($LASTEXITCODE -eq 0) { dotnet run --project $app --no-build -- export --from $from --to $to }
```

### Other options

| Command | Purpose |
|---|---|
| `classify --limit 5` | Sends at most 5 conversations to the AI. Useful to test before a large period. |
| `classify --force` | Reclassifies everything, for example after changing the prompt. |
| `mask --force` | Re-masks everything, for example after changing `CompanyNames`. |
| `<command> --help` | Shows the options of any command. |

Exit codes: `0` (success), `1` (error), `2` (cancelled with Ctrl+C).

The app's log and help messages are in Portuguese.

## Database

| Table | Contents |
|---|---|
| `conversations` | Conversations: Chatwoot id, inbox, status, contact, dates. |
| `messages` | Messages: type, sender, original text and masked text. |
| `classifications` | One row per conversation: status, category, confidence, subject, justification, error. |
| `extraction_runs` | History of extract runs. |

The `vw_classification` view joins the classified conversations with the first contact (`contact`) and the agents who took part (`agents`):

```powershell
docker exec chatwoot-classifier-db psql -U classifier -d chatwoot_classifier -c "select conversation_id, status, category, confidence, subject from vw_classification order by created_at;"
```

## Logs

Logs go to the console only and are not written to a file. They contain ids, counts, statuses and error codes, never message text. To keep the log of a run:

```powershell
dotnet run --project src/ChatwootClassifier -- classify 2>&1 | Tee-Object -FilePath classify.log
```

## Data security

- Only masked text is sent to OpenAI, and only after the PII check.
- OpenAI requests use `store: false`.
- Postgres is bound to `127.0.0.1`.
- Secrets live in user-secrets or environment variables, never in versioned files.
- `.env`, `appsettings.development.json`, `exports/`, and `.xlsx`, `.csv` and `.log` files are git-ignored.
- The original message text is **not encrypted** in the database. This was a deliberate choice for an app that runs locally.

## Tests

The database tests create and drop their own databases (`chatwoot_classifier_test*`) on the same Postgres, using the connection string from user-secrets.

```powershell
dotnet test
```

## Code layout

| Folder | Contents |
|---|---|
| [src/ChatwootClassifier/Chatwoot](src/ChatwootClassifier/Chatwoot) | Chatwoot API client. |
| [src/ChatwootClassifier/Extraction](src/ChatwootClassifier/Extraction) | `extract` command. |
| [src/ChatwootClassifier/Masking](src/ChatwootClassifier/Masking) | Masking rules and PII detector. |
| [src/ChatwootClassifier/Ai](src/ChatwootClassifier/Ai) | Transcript building, OpenAI client and `classify` command. |
| [src/ChatwootClassifier/Export](src/ChatwootClassifier/Export) | `export` command. |
| [src/ChatwootClassifier/Data](src/ChatwootClassifier/Data) | Entities, DbContext and migrations. |
| [src/ChatwootClassifier/Prompts](src/ChatwootClassifier/Prompts) | Prompt sent to OpenAI. |
| [tests/ChatwootClassifier.Tests](tests/ChatwootClassifier.Tests) | xUnit tests. |

The original implementation plan (in Portuguese) is in [IMPLEMENTATION_PLAN.md](IMPLEMENTATION_PLAN.md).
