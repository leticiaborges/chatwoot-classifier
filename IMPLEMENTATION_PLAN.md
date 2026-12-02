# Plano de implementação — Chatwoot Classifier

Console app .NET 10 · EF Core 10 + Npgsql · Postgres 18 local (Docker) · OpenAI API.
Fluxo: `extract` → `mask` → `classify` → `export`. Cada etapa é reexecutável e independente.

Cada etapa termina com um **critério de pronto** verificável antes de seguir.

---

## Etapa 0 — Setup do ambiente e segredos

- [ ] Criar solução (`net10.0`): `ChatwootClassifier.slnx` com projetos `ChatwootClassifier` (console) e `ChatwootClassifier.Tests` (xUnit). Fixar o SDK em `global.json`.
- [ ] `docker-compose.yml` com `postgres:18`, porta `127.0.0.1:5432:5432`, volume nomeado montado em `/var/lib/postgresql` (no Postgres 18 a imagem mudou o caminho do PGDATA), senha vinda de `.env`.
- [ ] `.gitignore`: `.env`, `*.csv`, `exports/`, `appsettings.*.local.json`, `bin/`, `obj/`.
- [ ] `dotnet user-secrets` para: `Chatwoot:BaseUrl`, `Chatwoot:AccountId`, `Chatwoot:ApiToken`, `OpenAI:ApiKey`, `ConnectionStrings:Default`.
- [ ] `appsettings.json` versionado **só com valores não sensíveis** (modelo, limites, ids das inboxes, truncamento).
- [ ] Pacotes (versões 10.x): `Npgsql.EntityFrameworkCore.PostgreSQL`, `Microsoft.EntityFrameworkCore.Design`, `Microsoft.Extensions.Hosting`, `Microsoft.Extensions.Http.Resilience` (Polly), `Serilog.Extensions.Hosting`, `Serilog.Sinks.Console`, `System.CommandLine`.

**Pronto quando:** `dotnet --version` mostra 10.x, `SELECT version()` mostra PostgreSQL 18, `docker compose up -d` sobe o banco só em localhost e `dotnet run -- --help` lista os comandos.

---

## Etapa 1 — Modelo de dados e migrations

- [ ] Entidades (nomes em inglês, snake_case no banco):
  - `Conversation`: `Id` (id do Chatwoot), `InboxId`, `Status`, `ContactId`, `ContactName`, `CreatedAt`, `LastActivityAt`.
  - `Message`: `Id`, `ConversationId`, `MessageType`, `IsPrivate`, `SenderType`, `SenderName`, `CreatedAt`, `OriginalText`, `MaskedText` (nullable).
  - `ContactName`/`SenderName` são dados pessoais, usados apenas pelo `mask` para substituir nomes por `[CLIENTE]`/`[AGENTE]`; nunca vão para a IA nem para o export.
  - `Classification`: `ConversationId` (PK/FK), `Category`, `Confidence`, `Subject`, `Justification`, `Status` (`ok`/`pii_check_failed`/`skipped`/`error`), `ClassifiedAt`, `ErrorMessage`.
  - `ExtractionRun`: `Id`, `From`, `To`, `StartedAt`, `FinishedAt`, `ConversationsCount`, `MessagesCount`.
- [ ] Constraint `CHECK` em `category` com os 5 valores: `Dúvida|Bug|Solicitação|Reclamação|Elogio`.
- [ ] Migration inicial + view `vw_classification` (conversa, data, inbox, category, confidence, subject).

**Pronto quando:** `dotnet ef database update` cria as tabelas e a view.

---

## Etapa 2 — Comando `extract`

- [ ] `ChatwootClient` (typed `HttpClient`, header `api_access_token`, retry/backoff para 429/5xx).
- [ ] Listar conversas paginadas filtrando inboxes WhatsApp (config) e período `--from/--to` (`created_at`), todos os status.
- [ ] Para cada conversa, buscar mensagens (paginação por `before`).
- [ ] Ignorar anexos/mídia — gravar apenas `content` textual.
- [ ] Upsert de `Conversation` e `Message` por id (idempotente).
- [ ] Registrar `ExtractionRun` com contagens.
- [ ] Logs: só ids e contagens. **Nunca** `content`.

**Pronto quando:** rodar duas vezes o mesmo período não duplica linhas e as contagens batem com o Chatwoot para uma amostra.

---

## Etapa 3 — Comando `mask` (anonimização)

- [ ] `PiiMasker` (classe pura, sem I/O — fácil de testar):
  1. Nomes conhecidos: nome do contato → `[CLIENTE]`, nomes de agentes → `[AGENTE]` (busca case/acento-insensível, por palavra inteira).
  2. Regex, nesta ordem: URL → `[URL]`, e-mail → `[EMAIL]`, CPF → `[CPF]`, CNPJ → `[CNPJ]`, cartão → `[CARTAO]`, telefone (BR com/sem +55/DDD) → `[TELEFONE]`, CEP → `[CEP]`, números longos (≥ 6 dígitos) → `[NUMERO]`.
- [ ] `PiiDetector`: roda os mesmos regex e retorna se ainda há match (camada de verificação).
- [ ] Comando aplica `PiiMasker` em mensagens com `MaskedText` nulo (ou `--force`) e grava `MaskedText`.
- [ ] Testes unitários com casos reais de formato (telefone com espaço/hífen/parênteses, CPF com/sem pontuação, URL com querystring, texto sem PII não alterado).

**Pronto quando:** testes passam e uma revisão manual de ~30 conversas mascaradas não mostra PII óbvia.

---

## Etapa 4 — Comando `classify`

- [ ] Seleção: conversas sem `Classification` **ou** com `LastActivityAt > ClassifiedAt`.
- [ ] Montar transcrição: só `incoming`/`outgoing` com `IsPrivate = false`, ordem cronológica, prefixo `CLIENTE:`/`AGENTE:`, usando `MaskedText`. Truncar nas primeiras N mensagens do cliente (config).
- [ ] Sem mensagem do cliente → `Status = skipped`, não chama a IA.
- [ ] **Gate de PII:** `PiiDetector` sobre a transcrição; se detectar → `Status = pii_check_failed`, não chama a IA.
- [ ] `OpenAiClassifier` (typed `HttpClient`):
  - Structured Outputs com JSON Schema: `category` (enum dos 5 valores), `confidence` (0–1), `subject` (string), `justification` (string).
  - `store: false`, `temperature` baixa, modelo mini (config).
  - Prompt de sistema: definição de cada categoria com exemplos; escolher **uma** (a predominante); `subject` em português, até ~10 palavras, sem nomes/números/dados identificáveis.
- [ ] Pós-processamento: `PiiDetector` no `subject` → se detectar, aplicar `PiiMasker` antes de gravar.
- [ ] Erros (timeout, 4xx/5xx após retries) → `Status = error` + `ErrorMessage` **sem** corpo da requisição.
- [ ] Opções: `--limit` e `--dry-run` (mostra quantas iriam, não envia nada).

**Pronto quando:** `--dry-run` mostra contagens coerentes; rodar com `--limit 20` classifica e uma revisão manual concorda com a maioria.

---

## Etapa 5 — Comando `export`

- [ ] Ler `vw_classification` e gerar CSV (UTF-8 com BOM para abrir no Excel) em `exports/` (ignorado no git).
- [ ] Colunas: `conversation_id, created_at, inbox_id, category, confidence, subject`. **Sem** textos nem `justification`.
- [ ] Filtro opcional por período.

**Pronto quando:** CSV abre no Excel com acentos corretos e sem nenhum dado pessoal.

---

## Etapa 6 — Validação ponta a ponta

- [ ] Rodar o fluxo completo num período curto (ex.: 1 semana).
- [ ] Conferir: contagens por status, distribuição por categoria, amostra de `pii_check_failed` (ajustar regex se for falso positivo).
- [ ] `grep` nos logs por padrões de telefone/e-mail/CPF → deve vir vazio.
- [ ] Rodar o período completo.

**Pronto quando:** fluxo completo sem erros inesperados e logs sem PII.

---

## Etapa 7 — Encerramento (checklist de descarte)

- [ ] Entregar o CSV/relatório.
- [ ] `docker compose down -v` (remove o volume do banco).
- [ ] Revogar o token do Chatwoot e desativar o usuário dedicado.
- [ ] Revogar a API key e arquivar o project da OpenAI.
- [ ] `dotnet user-secrets clear`.
- [ ] Apagar CSVs intermediários que não forem necessários.

---

## Ordem e dependências

```
0 Setup → 1 Modelo → 2 extract → 3 mask → 4 classify → 5 export → 6 Validação → 7 Encerramento
```

A Etapa 3 (`PiiMasker`/`PiiDetector`) pode ser desenvolvida em paralelo à Etapa 2, por ser lógica pura com testes.
