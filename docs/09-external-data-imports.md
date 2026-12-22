# External data imports — CRM, BuildingConnected, Workday and others

> Status: **design for discussion — not implemented** · Date: 17 Dec 2026
> Applies to: PreconicAI (the code that was called Gridline)
> Reference studied (read-only): `hpm-api`, `hpm-react`, the BidCalc database and the HPM Logic Apps exports

This document describes how PreconicAI should pull data in from other systems — a CRM (Dynamics 365, Salesforce, HubSpot …), BuildingConnected, Workday, an ERP such as JD Edwards, or anything else a customer uses — **without changing the way projects are created today**.

Every company on PreconicAI uses different tools, so the design is a **connector framework**: one common pipeline, and a small adapter ("connector") per external system. A company turns on only the connectors it needs.

Items marked **⚑ Decision** are collected in [section 15](#15-decisions-to-confirm).

---

## Contents

1. [What stays the same](#1-what-stays-the-same)
2. [How HPM does it today (reference)](#2-how-hpm-does-it-today-reference)
3. [What we keep and what we change](#3-what-we-keep-and-what-we-change)
4. [Core ideas](#4-core-ideas)
5. [Data model](#5-data-model)
6. [The connector contract](#6-the-connector-contract)
7. [The five ways data comes in](#7-the-five-ways-data-comes-in)
8. [Field mapping and who owns a field](#8-field-mapping-and-who-owns-a-field)
9. [Matching and duplicates](#9-matching-and-duplicates)
10. [Connector notes per system](#10-connector-notes-per-system)
11. [Screens](#11-screens)
12. [Security](#12-security)
13. [Reliability, jobs and monitoring](#13-reliability-jobs-and-monitoring)
14. [Step-by-step build plan](#14-step-by-step-build-plan)
15. [Decisions to confirm](#15-decisions-to-confirm)
16. [Appendix A — HPM CRM fields → PreconicAI](#appendix-a--hpm-crm-fields--preconicai)
17. [Appendix B — HPM BuildingConnected tables → PreconicAI](#appendix-b--hpm-buildingconnected-tables--preconicai)

---

## 1. What stays the same

**Start a project** keeps its two current options exactly as they are:

| Option | Today | After this work |
|---|---|---|
| Import from Excel | Upload the filled import template → check → create | **Unchanged** |
| Blank project | Type the name and details → create | **Unchanged** |
| **Import from a connected app** | — | **New, third option**, only shown when the company has at least one connector that can supply projects |

Nothing in this design changes existing tables' meaning, existing endpoints, the Excel template or the calc. Connectors only **create or update** records through the same code paths the app already uses (`POST /projects`, the import service, staff and partner endpoints), so every rule, check and activity log entry still applies.

---

## 2. How HPM does it today (reference)

### 2.1 The pattern

Every HPM integration follows the same three-step shape:

```
External system ──► Azure Logic App (one per system, per environment)
                       │  pulls data on a schedule, or on demand
                       ▼
                    Import_* staging tables in BidCalc (raw copy, external column names)
                       │
                       ▼  Logic App calls an hpm-api endpoint with a shared secret in the body
                    hpm-api  Reference/Import_*Process  →  stored procedure merges staging → app tables
```

### 2.2 The integrations

| System | Logic Apps (HPM names) | Staging tables | hpm-api endpoint → stored procedure | Result in HPM |
|---|---|---|---|---|
| **Dynamics 365 CRM** — scheduled | `BidCalc-GetOpportunities` | `Import_CRM_Opportunities`, `Import_CRM_RiskEval` → `Import_CRM` | `Reference/Import_DynamicsSyncProcess` → `sp_Import_CRM_Projects` | New projects created, existing projects' CRM fields refreshed |
| **Dynamics 365 CRM** — search | `BidCalc-SearchOpportunities` | — (live call) | `PUT Reference/SearchCrm` → Logic App | List of matching opportunities |
| **Dynamics 365 CRM** — sync one | `BidCalc-GetOpportunities-Single` | same as scheduled | `POST Reference/SearchCrm` (`SyncCrmCommand`, sends `syncid`) → Logic App | One opportunity pulled now |
| **BuildingConnected** (2 tenants: HITT and Americon "AC") | `HPM-BC2-Get-Projects / BidPackages / Bids / Invites`, `HPM-BC2-Update-*` | `Import_BC_Projects`, `Import_BC_BidPackages`, `Import_BC_Invites`, `Import_BC_Bids`, `Import_BC_BidAttachments`, `Import_BC_Contacts`, `Import_BC_Changes` | `Import_BcSyncProcess` → `sp_syncBC_Project`; `Import_BcProcess` → `sp_syncBC_Import`; `SyncBcProject` (on demand, tracked in `IntegrationStatus`); token endpoints `Bc2_Token`, `Bc2AC_Token` | A bid quote linked to a BC project; trades, invites, bids, attachments and subcontractor contacts brought in |
| **Workday** (employees) | `BidCalc-GetEmployeesWorkDay` | `Import_Employees_Inbound` | `import_WdEmployeeSyncProcess` → `sp_Import_Ceridien_Employees` | Employee list with posting rate, group, business unit |
| **JD Edwards** (subcontractors / vendors, backlog) | `HPM-JDE-BackLog` | `Import_JDESubcontractors` | `Import_JdeSubcontractorSync` → `sp_syncJDEContractors` | Subcontractor qualification, insurance, backlog, watch list |
| **TradeTapp** (prequalification) | `BidCalc-TradeTapp` | `Import_TradeTapp` (raw JSON) | `Import_TradeTapp_Process` | Prequal data on subcontractors |

### 2.3 The CRM rules inside `sp_Import_CRM_Projects`

Useful as a starting point for PreconicAI's "auto-create" filters:

1. Take the **latest** import row per CRM opportunity (`MAX(OpportunityImportID)` per `hitt_projectid`).
2. Only opportunities whose stage is **3. Budgeting, 4. Bidding, 5. Pending Award or 6. Awarded – Pending JDE Job Setup**, CRM `Status ≠ 2` (lost), and **Estimated Value > $100,000**.
3. Overlay the latest **Risk Evaluation** values (bid fee %, bid fee $, target efficiency, estimated value, anticipated final fee/profit, joint venture).
4. **Create** a project for each new opportunity (max 200 per run) with `sp_initProject`.
5. **Refresh** CRM fields on existing projects every run: state, business units, opportunity number, project/work type, accounts, fee fields; project status `Bidding` / `Lost Bid` from CRM status (but never touch a project already `Active`).
6. Push fee values into project properties, flag projects with no street address, recalc the dashboard, and link **business units** by name or by `BusinessUnits.MappingCRM`.

### 2.4 The UI in hpm-react

- `reference/SearchnSynchCRM.js`: search box → results table → click a row → "CRM Opportunity" modal (Opportunity #, Name, City, Address, Stage) → **Sync Now** → "Sync in progress…" → "Sync Process Complete".
- `setup/BCProjects.js`, `BidBuildingConnectedSync.js`, `BCSyncButton.js`: pick a BuildingConnected project for a bid quote, then sync it on demand; progress comes back through `IntegrationStatus`.

### 2.5 What works and what hurts

| Works well | Hurts |
|---|---|
| Staging tables keep a raw copy — easy to see what came in | Logic Apps are separate from the code: logic split between Azure, C# and SQL |
| The merge rules are explicit (stages, value threshold, "don't touch Active") | Built for one company (HITT; Americon bolted on as a second tenant) |
| On-demand search + sync is what users like | One Logic App per system **per environment** (Prod, Beta, Test …) |
| Run status table (`IntegrationStatus`) | Staging columns use the external system's names, with spaces (`[Opportunity Number]`) — tightly coupled |
| | Inbound calls are authorised by a shared secret inside the JSON body |
| | **Signed Logic App URLs are stored in the appsettings files in the repo** — anyone with the code can trigger them |
| | No per-field rule for "the user changed this, don't overwrite it" |

---

## 3. What we keep and what we change

| From HPM | In PreconicAI |
|---|---|
| Staging tables | **Keep**, but one generic table (`ExternalRecord`, raw JSON) for all systems and companies |
| Merge rules in stored procedures | **Move into C# connectors and a mapping table**, configurable per company |
| Logic Apps doing the pulling | **Built into the PreconicAI API** as background jobs. Logic Apps / Power Automate / Zapier remain possible through the **inbound API** (§7.4) for customers who prefer them |
| On-demand search + sync | **Keep** — becomes "Import from a connected app" in Start a project, and "Sync now" on Project profile |
| Business unit mapping (`MappingCRM`) | **Generalise** — value mapping tables per connection (divisions, branches, stages, roles, trades) |
| `IntegrationStatus` | **Keep the idea** — `SyncRun` + `SyncIssue`, visible to company admins |
| Shared secret in body, signed URLs in config | **Replace** — encrypted per-company secrets, OAuth, HMAC-signed webhooks, company API keys |

---

## 4. Core ideas

| Term | Meaning | Example |
|---|---|---|
| **Connector** | Code that knows how to talk to one kind of system | `dynamics365`, `salesforce`, `hubspot`, `buildingconnected`, `workday`, `jde`, `procore`, `csv`, `inbound-api` |
| **Connection** | One company's configured use of a connector: credentials, settings, schedule | "Northshore Builders — Dynamics 365 (prod org)" |
| **Entity** | The kind of thing being brought in | `project`, `staff`, `partner`, `partnerperson`, `bidpackage`, `bid`, `file` |
| **Canonical record** | The connector's output, in PreconicAI's own shape, independent of the source | `ExtProject { externalId, name, number, stage, value, address, … }` |
| **External record** | Raw copy of what came in (staging), plus its canonical form | JSON from Dynamics + `ExtProject` JSON |
| **Link** | "This PreconicAI row is that external record" | Project 42 ↔ Dynamics opportunity `b1c2…` |
| **Mapping** | Rules from canonical fields to PreconicAI fields, and value lists (stage, division …) | CRM stage "4. Bidding" → `bidding` |
| **Sync run** | One execution: a scheduled pull, an on-demand sync, a webhook batch | "Pulled 37 opportunities, created 2, updated 11, 1 issue" |

The pipeline is always the same, whatever the source:

```
 fetch  ──►  stage raw  ──►  normalise  ──►  match  ──►  map  ──►  apply  ──►  link + log
(connector)  ExternalRecord   canonical      Link /       Mapping    existing    SyncRun,
                                             rules        tables     endpoints   ActivityEvent
```

---

## 5. Data model

New migration (e.g. `016_integrations.sql` — number depends on what lands first). PreconicAI naming rules apply: no underscores, PascalCase, every table has `CompanyId`.

```sql
-- 5.1 A company's configured connector
CREATE TABLE IntegrationConnection (
  ConnectionId   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  CompanyId      bigint NOT NULL REFERENCES Company,
  Connector      text   NOT NULL,                 -- 'dynamics365','salesforce','hubspot','buildingconnected','workday','jde','procore','csv','inboundapi'
  DisplayName    text   NOT NULL,                 -- 'Dynamics 365 (prod)'
  Entities       text[] NOT NULL,                 -- which entities this connection supplies: {'project'} / {'staff'} / {'project','bid','file'}
  Settings       jsonb  NOT NULL DEFAULT '{}',    -- non-secret: org URL, filters, auto-create rules, schedule
  SecretBlob     bytea,                           -- encrypted (Data Protection): client secret, refresh token, API key
  Status         text   NOT NULL DEFAULT 'draft' CHECK (Status IN ('draft','active','paused','error')),
  LastOkAt       timestamptz, LastError text,
  CreatedAt      timestamptz NOT NULL DEFAULT now(), CreatedBy bigint REFERENCES AppUser,
  ChangedAt      timestamptz NOT NULL DEFAULT now(), ChangedBy bigint REFERENCES AppUser,
  RowRev         int NOT NULL DEFAULT 1,
  UNIQUE (CompanyId, lower(DisplayName))
);

-- 5.2 Staging: everything that came in, raw + canonical
CREATE TABLE ExternalRecord (
  ExternalRecordId bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  CompanyId      bigint NOT NULL,
  ConnectionId   bigint NOT NULL REFERENCES IntegrationConnection ON DELETE CASCADE,
  Entity         text   NOT NULL,
  ExternalId     text   NOT NULL,                 -- the source system's id
  ExternalNo     text,                            -- human number: opportunity no., BC project no.
  Raw            jsonb  NOT NULL,
  Canonical      jsonb  NOT NULL,
  SourceChangedAt timestamptz,                    -- modified date in the source, for delta pulls
  Hash           text   NOT NULL,                 -- skip unchanged records
  SeenAt         timestamptz NOT NULL DEFAULT now(),
  UNIQUE (ConnectionId, Entity, ExternalId)
);

-- 5.3 Link between a PreconicAI row and an external record
CREATE TABLE ExternalLink (
  LinkId         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  CompanyId      bigint NOT NULL,
  ConnectionId   bigint NOT NULL REFERENCES IntegrationConnection ON DELETE CASCADE,
  Entity         text   NOT NULL,
  ExternalId     text   NOT NULL,
  LocalTable     text   NOT NULL,                 -- 'Project','Staff','TradePartner','Trade','Bid','Document'
  LocalId        bigint NOT NULL,
  SyncMode       text   NOT NULL DEFAULT 'pull' CHECK (SyncMode IN ('pull','once','off')),   -- keep syncing, imported once, or unlinked
  LinkedAt       timestamptz NOT NULL DEFAULT now(), LinkedBy bigint REFERENCES AppUser,
  LastSyncedAt   timestamptz,
  UNIQUE (ConnectionId, Entity, ExternalId),
  UNIQUE (ConnectionId, LocalTable, LocalId)
);

-- 5.4 Field rules and value lists
CREATE TABLE IntegrationFieldMap (
  FieldMapId     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  ConnectionId   bigint NOT NULL REFERENCES IntegrationConnection ON DELETE CASCADE,
  Entity         text NOT NULL,
  SourcePath     text NOT NULL,                   -- canonical field, or a raw JSON path for custom fields: 'raw.hitt_rfpduedate'
  TargetField    text NOT NULL,                   -- 'Project.BidDueOn', 'Project.Attr.Architect'
  Transform      text,                            -- 'date','money','statecode','valuemap:stage','trim','upper'
  Ownership      text NOT NULL DEFAULT 'untiledited' CHECK (Ownership IN ('external','local','untiledited')),
  IsActive       boolean NOT NULL DEFAULT true,
  UNIQUE (ConnectionId, Entity, TargetField)
);
CREATE TABLE IntegrationValueMap (
  ValueMapId     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  ConnectionId   bigint NOT NULL REFERENCES IntegrationConnection ON DELETE CASCADE,
  ListName       text NOT NULL,                   -- 'stage','division','branch','staffrole','projecttype','csi'
  SourceValue    text NOT NULL,
  TargetValue    text,                            -- NULL = ignore this value
  UNIQUE (ConnectionId, ListName, lower(SourceValue))
);

-- 5.5 Remember which fields a user changed by hand (for 'untiledited' ownership)
CREATE TABLE ExternalFieldEdit (
  LinkId         bigint NOT NULL REFERENCES ExternalLink ON DELETE CASCADE,
  TargetField    text   NOT NULL,
  EditedAt       timestamptz NOT NULL DEFAULT now(), EditedBy bigint REFERENCES AppUser,
  PRIMARY KEY (LinkId, TargetField)
);

-- 5.6 Runs, issues and the job queue
CREATE TABLE SyncRun (
  SyncRunId      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  CompanyId      bigint NOT NULL,
  ConnectionId   bigint NOT NULL REFERENCES IntegrationConnection ON DELETE CASCADE,
  Kind           text NOT NULL CHECK (Kind IN ('scheduled','ondemand','webhook','inbound','backfill','test')),
  Entity         text,
  StartedAt      timestamptz NOT NULL DEFAULT now(), FinishedAt timestamptz,
  StartedBy      bigint REFERENCES AppUser,
  Status         text NOT NULL DEFAULT 'running' CHECK (Status IN ('queued','running','ok','partial','failed')),
  Fetched int DEFAULT 0, Created int DEFAULT 0, Updated int DEFAULT 0, Skipped int DEFAULT 0, Failed int DEFAULT 0,
  Cursor         text,                            -- delta token / last modified date for the next run
  Message        text
);
CREATE TABLE SyncIssue (
  SyncIssueId    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  SyncRunId      bigint NOT NULL REFERENCES SyncRun ON DELETE CASCADE,
  ExternalRecordId bigint REFERENCES ExternalRecord ON DELETE SET NULL,
  Severity       text NOT NULL CHECK (Severity IN ('info','warning','error')),
  Code           text NOT NULL,                   -- 'unmapped-value','duplicate-match','validation','source-error'
  Message        text NOT NULL,
  ResolvedAt     timestamptz, ResolvedBy bigint REFERENCES AppUser
);
CREATE TABLE IntegrationJob (                    -- simple Postgres queue (FOR UPDATE SKIP LOCKED)
  JobId          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  ConnectionId   bigint NOT NULL REFERENCES IntegrationConnection ON DELETE CASCADE,
  Kind           text NOT NULL, Payload jsonb NOT NULL DEFAULT '{}',
  RunAfter       timestamptz NOT NULL DEFAULT now(),
  Attempts       int NOT NULL DEFAULT 0, LockedUntil timestamptz, DoneAt timestamptz, LastError text
);

-- 5.7 Project attributes that have no column (Architect, LEED level, union labour …)
CREATE TABLE ProjectAttribute (
  ProjectId      bigint NOT NULL REFERENCES Project ON DELETE CASCADE,
  AttrKey        text   NOT NULL,                 -- defined per company in Administration
  AttrValue      text,
  PRIMARY KEY (ProjectId, AttrKey)
);
```

Existing columns used as-is: `Project.CrmRef` (external number) and `Project.CrmValue` (estimated value) already exist and become the "CRM" summary shown on the project; `ExternalLink` is the real link.

---

## 6. The connector contract

One C# interface; each system is one class (plus its settings form in the web app).

```csharp
public interface IConnector
{
    string Key { get; }                                   // "dynamics365"
    string Name { get; }                                  // "Microsoft Dynamics 365"
    IReadOnlyList<string> Entities { get; }               // what it can supply
    ConnectorCapabilities Can { get; }                    // Search, DeltaPull, Webhook, PushBack, Files

    Task<TestResult> Test(ConnectionContext c, CancellationToken ct);

    // On-demand: "Import from a connected app" search box
    Task<IReadOnlyList<ExternalSummary>> Search(ConnectionContext c, string entity, string text, CancellationToken ct);

    // One record now (Sync now / pick from search)
    Task<ExternalItem> FetchOne(ConnectionContext c, string entity, string externalId, CancellationToken ct);

    // Scheduled: everything changed since the cursor; returns pages and the next cursor
    IAsyncEnumerable<ExternalPage> FetchChanged(ConnectionContext c, string entity, string? cursor, CancellationToken ct);

    // Turn the raw JSON into PreconicAI's canonical shape for that entity
    object Normalise(string entity, JsonElement raw);

    // Optional: webhook verification and parsing
    Task<IReadOnlyList<ExternalItem>> ParseWebhook(ConnectionContext c, HttpRequest req, CancellationToken ct) => throw new NotSupportedException();
}
```

Canonical shapes (the only thing the rest of the pipeline knows about):

```csharp
record ExtProject(string ExternalId, string? Number, string Name, string? Stage, decimal? Value, string? Client,
                  string? Street, string? City, string? State, string? Zip, DateOnly? BidDue,
                  DateOnly? BuildStart, DateOnly? BuildEnd, string? ProjectType, string? ContractType,
                  string? Division, string? Branch, IReadOnlyDictionary<string,string?> Extra);
record ExtStaff(string ExternalId, string? EmployeeNo, string FullName, string? Email, string? Role,
                decimal? HourlyCost, string? Division, string? Branch, bool Active);
record ExtPartner(string ExternalId, string Name, string? TaxId, string? Address, string? City, string? State,
                  string? Zip, IReadOnlyList<string> Trades, string? Qualification, DateOnly? InsuranceExpires, bool Active);
record ExtPartnerPerson(string ExternalId, string PartnerExternalId, string Name, string? Email, string? Phone);
record ExtBidPackage(string ExternalId, string ProjectExternalId, string Name, string? Number, DateTimeOffset? BidsDue);
record ExtBid(string ExternalId, string BidPackageExternalId, string PartnerExternalId, string? State,
              decimal? Total, DateTimeOffset? SubmittedAt, string? Notes);
record ExtFile(string ExternalId, string ParentEntity, string ParentExternalId, string FileName, string DownloadUrl);
```

Adding a new system = one connector class + its settings form + default field maps. Nothing else changes.

---

## 7. The five ways data comes in

### 7.1 On demand — "Import from a connected app" (the HPM CRM search, generalised)

```
Start a project → [Import from Excel] [Blank project] [Import from a connected app]
                                                         │
  1  choose connection (if more than one)  ── "Dynamics 365 (prod)"
  2  search box  ──►  GET /api/integrations/{connectionId}/search?entity=project&q=harbor
                       connector.Search → list: number · name · city · stage · value · "already imported" flag
  3  pick one     ──►  GET /api/integrations/{connectionId}/preview?entity=project&externalId=...
                       FetchOne → Normalise → Map → shows the PreconicAI fields that will be filled,
                       unmapped values highlighted (e.g. "Business unit 'Healthcare-East' has no match")
  4  Create       ──►  POST /api/integrations/{connectionId}/import  { entity, externalId, options }
                       → same create path as a blank project (ProjectNo generated as today,
                         or the external number if the company chose that — ⚑ D5)
                       → ExternalLink (SyncMode = 'pull' or 'once')
                       → opens the new project
```

If the record is already linked to a project, step 3 says so and offers **Open project** or **Sync now** instead of creating a duplicate.

### 7.2 Scheduled pull — keep linked projects (and staff, partners) up to date

- Each active connection has a schedule in `Settings` (default: every 30 minutes for projects, nightly for staff and partners).
- A background service (same style as the existing `RecalcAnnounceHostedService`) queues an `IntegrationJob`; workers pick jobs with `FOR UPDATE SKIP LOCKED`.
- Delta pulls use the connector's cursor (modified-since date or delta token) saved on the last `SyncRun`.
- **Updates** linked records following field ownership (§8).
- **Creates** new projects only if the company switches on **auto-create rules** (off by default). The HPM rules become one example configuration:

```json
"autoCreate": {
  "enabled": true,
  "when": [
    { "field": "stage", "in": ["3. Budgeting", "4. Bidding", "5. Pending Award", "6. Awarded - Pending JDE Job Setup"] },
    { "field": "status", "notIn": ["2"] },
    { "field": "value", "gt": 100000 }
  ],
  "maxPerRun": 200
}
```

### 7.3 Webhooks — the source pushes changes

For systems that can call us (HubSpot, Salesforce outbound messages/platform events, Procore, Autodesk webhooks):

- `POST /api/integrations/webhook/{connectionPublicKey}` — public URL, unique per connection.
- Verified with the connector's signature scheme (HMAC header) — never a secret in the body.
- The body is only stored and queued (`IntegrationJob`), returning 202 within milliseconds; the job then does `FetchOne` for each changed id (we trust our own fetch, not the pushed payload).

### 7.4 Inbound API — for customers who have their own middleware

Some customers will want to keep Logic Apps, Power Automate, Zapier, MuleSoft or a nightly script. They push canonical records to us:

```
POST /api/integrations/inbound/{entity}          (entity = project | staff | partner | partnerperson)
Authorization: Bearer <company integration key>   (created in Administration → Integrations, shown once, hashed in DB)
Idempotency-Key: <their id + version>
Body: [ { "externalId": "...", "name": "...", ... } ]    (canonical shape, §6)
```

- Up to 500 records per call; each record is staged, matched, mapped and applied exactly like a pull.
- Response lists per-record results (`created`, `updated`, `skipped`, `error` + message).
- This is the replacement for HPM's "Logic App writes staging tables, then calls `Import_*Process` with a secret".

### 7.5 File drop — CSV / Excel / SFTP

For systems with no API (older ERPs, HR exports):

- Upload in Administration → Integrations → *CSV connection* → choose entity → map columns once (saved) → import.
- Optional SFTP folder polled nightly (phase 3).
- Same pipeline, so the same field ownership and issue list.

---

## 8. Field mapping and who owns a field

### 8.1 Default maps

Each connector ships default `IntegrationFieldMap` rows per entity; a company admin can change them. Custom fields in the source can be mapped with a raw JSON path (`raw.hitt_rfpduedate`) to a column or to a **project attribute** (§5.7).

### 8.2 Transforms

`trim`, `upper`, `date`, `money` (handles "$1,200,000.00"), `percent`, `statecode` ("Virginia" → `VA`), `valuemap:<list>` (looks up `IntegrationValueMap`), `split:<n>`, `default:<value>`.

### 8.3 Ownership — the rule HPM didn't have

| Ownership | Meaning | Good for |
|---|---|---|
| `external` | Source always wins; the field is read-only in PreconicAI while linked (shown with a small link icon) | CRM opportunity number, client, address |
| `local` | Imported once on create, never overwritten | Project name (estimators often rename) |
| `untiledited` (default) | Source updates it **until a user edits it in PreconicAI**; then it stops (recorded in `ExternalFieldEdit`) and the project shows "changed here — CRM value is X" with a **Use CRM value** button | Stage, value, bid due date, schedule dates |

### 8.4 Value lists (generalised `MappingCRM`)

`IntegrationValueMap` translates source values to PreconicAI values:

| List | Source value (example) | PreconicAI value |
|---|---|---|
| `stage` | 3. Budgeting / 4. Bidding / 5. Pending Award / 6. Awarded… / status 2 | `pursuit` / `bidding` / `submitted` / `awarded` / `lost` |
| `division` | "Healthcare", "Mission Critical" | Division id |
| `branch` | "Falls Church", "Atlanta" | Branch id |
| `staffrole` | "Senior Project Manager" | Staff role id |
| `csi` | BuildingConnected bid package "09 - Drywall" | CSI code `09 21 16` |

Unknown values never fail the whole run: the record is applied without that field and a `SyncIssue` (`unmapped-value`) is raised with a **Map it** shortcut.

---

## 9. Matching and duplicates

Order of checks when a record arrives:

1. **Linked already?** `ExternalLink (ConnectionId, Entity, ExternalId)` → update that row.
2. **Same number?** e.g. `Project.CrmRef = ExternalNo` for this company → propose a link (on-demand: ask the user; scheduled: raise `duplicate-match` issue, don't create).
3. **Staff:** match by work email, then employee number (`Staff.StaffNo`).
4. **Partners:** match by tax id, then normalised name + state; fuzzy matches become issues, never automatic merges.
5. Otherwise → create (only if allowed by the flow: on-demand pick, auto-create rule, or inbound API).

---

## 10. Connector notes per system

> External APIs change — confirm endpoints, scopes and limits against each vendor's current documentation when building that connector.

| Connector | Entities | Auth (typical) | Delta strategy | Notes |
|---|---|---|---|---|
| **Microsoft Dynamics 365 / Dataverse** | project (opportunity), partner (account) | Entra ID app registration, client credentials; per-company tenant + org URL | `modifiedon` filter, or Dataverse change tracking | The HPM case. Custom fields (`hitt_*`) mapped via raw paths. Risk evaluation is a related entity → fetched with the opportunity. |
| **Salesforce** | project (Opportunity), partner (Account) | OAuth (connected app) | `SystemModstamp` / `LastModifiedDate` | Outbound messages or platform events as webhooks later. |
| **HubSpot** | project (deal), partner (company) | Private app token or OAuth | `hs_lastmodifieddate` search | Has webhooks. |
| **BuildingConnected (Autodesk)** | project link, bidpackage, bid, partner, partnerperson, file | Autodesk OAuth (user-authorised) | Modified dates; per-project sync | Per-project link like HPM's `SyncBcProject`. Bid packages → trades, invites + bids → bids, attachments → proposal documents (with "Include in PDF"), bidder companies/contacts → partners. HPM ran two BC tenants (HITT, Americon) — in PreconicAI that's simply two connections. |
| **Workday** | staff | Integration system user; RaaS custom report (JSON) or web services | Full nightly (small data) | HPM's import fields: employee no., name, email, position, posting rate, employee group, business unit, market sector → `Staff` + role + division. Rates feed the Crew plan "Update posting rates". |
| **Other HR / payroll** (Ceridian Dayforce, ADP, BambooHR …) | staff | Vendor specific | Nightly | Same canonical `ExtStaff`; or CSV. |
| **JD Edwards / ERP** | partner (vendors), backlog | AIS REST or a scheduled export | Nightly | HPM fields: tax id, address, qualification, MSA status, insurance compliance, limits, backlog, watch list → `TradePartner` + attributes. |
| **TradeTapp / prequal tools** | partner qualification | API key | Nightly | Qualification status and expiry on the partner. |
| **Procore** | project (later: commitments) | OAuth | Webhooks | For customers who start projects in Procore. |
| **CSV / Excel / SFTP** | any | — | Manual or nightly | §7.5 |
| **Inbound API** | project, staff, partner, partnerperson | Company integration key | Pushed by customer | §7.4 |

---

## 11. Screens

### 11.1 Administration → Integrations (new tab, `integrations.manage` capability)

- **Connections list:** name, connector, entities, status (Active / Paused / Error), last OK sync, issues count, **Sync now**, **Pause**.
- **Add connection:** pick a connector → its settings form (org URL, tenant, client id; secret fields write-only) or **Connect with …** (OAuth) → **Test connection**.
- **Mapping:** per entity, the field map table (source → target, transform, ownership) and value lists with "unmapped values seen" at the top.
- **Schedule & rules:** pull interval, auto-create rules (§7.2).
- **Runs:** history of `SyncRun` with counts; open a run to see records and issues.
- **Issues:** open `SyncIssue` list with actions: Map it, Link to existing, Ignore, Retry.
- **Integration keys** (inbound API): create, label, last used, revoke.

### 11.2 Start a project

Third option **Import from a connected app** (§7.1). Hidden if the company has no connection that supplies projects. The Excel and blank options are untouched.

### 11.3 Project profile

- "Linked to **Dynamics 365 · Opportunity 0012345** · last synced 10 min ago · **Sync now** · Unlink"
- Fields owned by the source show a link icon; fields that stopped syncing show "changed here — CRM value is X · Use CRM value".
- Scope match / Bid board (when BuildingConnected is linked): "Bids from BuildingConnected · last synced …" per trade.

### 11.4 Staff and partners (Administration)

- Source badge (Workday / JDE / manual), read-only on `external` fields, and the last sync time.

Vocabulary follows the app rules: new names on screen, `data-was` for HPM terms ("Search & Sync CRM", "BC Projects").

---

## 12. Security

1. **Secrets** (client secrets, refresh tokens, API keys) are encrypted at rest with ASP.NET Data Protection (key ring on the `uploads` volume or a dedicated volume), never stored in appsettings or the repo, never returned by the API (write-only fields).
2. **Per-company isolation:** every table carries `CompanyId`; every query filters on it; a connection can only create/update rows in its own company.
3. **Least privilege** in the source system: read-only scopes; push-back is a separate, explicit capability (phase 4).
4. **Inbound authentication:** HMAC-signed webhooks per connection; company integration keys (hashed, revocable, scoped to entities) for the inbound API. No shared secrets inside request bodies.
5. **Outbound safety:** connectors call only the configured host for that connection (no URLs taken from incoming data); downloads (BC attachments) are size-limited and type-checked, stored through the existing `Storage` service.
6. **Permissions:** `integrations.manage` to configure; `projects.create` for on-demand import; Sync now needs editor access to the project.
7. **Audit:** every create/update writes the normal `ActivityEvent` with `via = "<connector>"` (e.g. "Dynamics 365 updated Stage: pursuit → bidding"); connection changes are audited too.
8. **Lesson from HPM:** signed Logic App trigger URLs are credentials — they should live in a vault, not in config files in source control.

---

## 13. Reliability, jobs and monitoring

| Concern | Approach |
|---|---|
| Long pulls | Paged `FetchChanged`; each page committed separately; cursor saved per page |
| Failures | Job retries with backoff (1, 5, 15, 60 min); after 5 failures the connection goes to `error` and admins get an email |
| Rate limits | Per-connector limiter (requests/second) and respect `Retry-After` |
| Idempotency | `ExternalRecord.Hash` skips unchanged records; inbound API honours `Idempotency-Key` |
| Partial runs | Each record is its own transaction; a bad record becomes a `SyncIssue`, the run continues (`partial`) |
| Volume | Staging rows older than 90 days pruned (keep latest per external id) |
| Visibility | Runs and issues screens; health endpoint shows connections in error; counts in request logs |
| Concurrency | One running job per connection + entity (advisory lock) |
| Testing | Each connector has a recorded-response test suite (no live calls in CI) and a "Test connection" button |

---

## 14. Step-by-step build plan

Not to be started yet — this is the order when it is.

### Phase 1 — Framework + CRM on demand (≈ 2–3 weeks)

| Step | Work | Done when |
|---|---|---|
| 1.1 | Migration: `IntegrationConnection`, `ExternalRecord`, `ExternalLink`, `IntegrationFieldMap`, `IntegrationValueMap`, `ExternalFieldEdit`, `SyncRun`, `SyncIssue`, `IntegrationJob`, `ProjectAttribute` | `--migrate-only` on fresh DB and on a copy of the VM backup |
| 1.2 | Secret store (Data Protection) + `IConnector` + registry + pipeline (stage → normalise → match → map → apply → link → log) | Unit tests with a fake connector |
| 1.3 | Apply step for **project** using the existing create/update code paths | Created projects identical to a blank-created project + mapped fields |
| 1.4 | Field ownership + value maps + issues | Tests for all three ownership modes |
| 1.5 | First connector: **Dynamics 365** (search, fetch one, normalise; HPM field defaults from Appendix A) | Search and import against a Dynamics sandbox |
| 1.6 | API: `/integrations` CRUD, test, search, preview, import, sync now, runs, issues | Access checks per company covered by tests |
| 1.7 | Web: Administration → Integrations (connections, mapping, runs, issues) | Playwright happy path |
| 1.8 | Web: Start a project → **Import from a connected app**; Project profile link panel | Excel and blank options unchanged (regression test) |

### Phase 2 — Scheduled sync, inbound API, staff (≈ 2 weeks)

| Step | Work | Done when |
|---|---|---|
| 2.1 | Background job runner (queue, retries, locks, schedules) | Survives app restart mid-run |
| 2.2 | Delta pulls + auto-create rules for projects | HPM-style rules reproduce HPM's selection on test data |
| 2.3 | **Inbound API** + integration keys | A Power Automate / curl push creates and updates projects |
| 2.4 | **Workday** (or CSV) connector for staff; "Update posting rates" uses the synced rates | Staff list matches source; Crew plan rates update |
| 2.5 | CSV/Excel connection with saved column mapping | Partners imported from a CSV |

### Phase 3 — BuildingConnected (≈ 3 weeks)

| Step | Work | Done when |
|---|---|---|
| 3.1 | Autodesk OAuth connection, project search, per-project link | Project linked to a BC project |
| 3.2 | Bid packages → trades (CSI value map), invites/bids → bids, bidder companies/contacts → partners | Bid board shows BC bidders and totals |
| 3.3 | Attachments → proposal documents (Include in PDF on), size/type checks | Trade package PDF includes BC proposals |
| 3.4 | Change detection like HPM's `Import_BC_Changes` → activity feed entries | "Bid revised by Acme Drywall: $1.20M → $1.18M" |

### Phase 4 — More connectors and push-back (as customers need)

- Salesforce, HubSpot, Procore, JDE/ERP vendors, TradeTapp prequal, SFTP drop.
- Optional push-back (e.g. update CRM stage/value when a bid is submitted or awarded) — separate capability, off by default.

---

## 15. Decisions to confirm

| # | Decision | Options | Recommended |
|---|---|---|---|
| D1 | Where pulling runs | Inside PreconicAI (background jobs) · external (Logic Apps etc.) only | **Inside**, plus the inbound API for customers who want their own middleware |
| D2 | First connector | Dynamics 365 · Salesforce · HubSpot · BuildingConnected · CSV | **Dynamics 365** (known from HPM) + **CSV** (works for everyone) |
| D3 | Auto-create projects from scheduled sync | Off by default · on | **Off by default**, rules per company |
| D4 | Default field ownership | external · local · until edited | **Until edited** |
| D5 | Project number for imported projects | Generated as today · external number | **Generated as today**; external number kept in `CrmRef` and shown alongside |
| D6 | Custom attributes | `ProjectAttribute` key/value · JSON column on Project | **`ProjectAttribute`** (queryable, per-company definitions) |
| D7 | Plans | Integrations on all plans · higher plans only | Product decision — CSV and inbound API on all plans, named connectors on higher plans is common |
| D8 | Linked fields editable? | Read-only when `external` · always editable | **Read-only when `external`**, with an Unlink option |

---

## Appendix A — HPM CRM fields → PreconicAI

Default map for the Dynamics 365 connector, based on `Import_CRM_Opportunities` / `Import_CRM` and `sp_Import_CRM_Projects`.

| HPM CRM field | PreconicAI target | Transform | Ownership |
|---|---|---|---|
| `hitt_projectid` (opportunity id) | `ExternalLink.ExternalId` | — | — |
| `Opportunity Number` | `Project.CrmRef` | trim | external |
| `Name` | `Project.ProjectName` | trim | local |
| `Estimated Value` (Risk Eval overrides when present) | `Project.CrmValue` | money | until edited |
| `Process Stage Name (Active Stage)` + `Status` | `Project.Stage` | valuemap:stage | until edited |
| `Account (Contract Holder)` / `CRM_AccountContractHolder` | `Project.ClientName` | trim | external |
| `Street`, `City`, `State` | `Project.Street`, `City`, `StateCode` | trim, statecode | external |
| `hitt_rfpduedate` | `Project.BidDueOn` | date | until edited |
| `Est Construction Start Date` / `End Date` | Project profile schedule dates | date | until edited |
| `Project Type` / `ProjectType` | `Project.ProjectType` | valuemap:projecttype | until edited |
| `Contract Type` | `Project.ContractType` | trim | until edited |
| `Primary Business Unit` (+ `Code`) | `Project.DivisionId` | valuemap:division | until edited |
| `Office` | `Project.BranchId` | valuemap:branch | until edited |
| `Secondary Business Unit` (+ %) | `ProjectAttribute: SecondaryBusinessUnit` | — | external |
| `Architect` | `ProjectAttribute: Architect` | — | external |
| `LEED Level`, `Union Labor`, `Joint Venture`, `Builders Risk`, `Project Size`, `Work Type`, `Account (End User)`, `Executive Sponsor`, `Contact (Decision Maker)` | `ProjectAttribute: …` | — | external |
| `Bid Fee (%)`, `Bid Fee ($)`, `Bid Target Efficiency`, `Final Target Efficiency`, anticipated final fee/profit (Risk Eval) | `ProjectAttribute: …` for now; later the fee markup on Price roll-up (⚑ needs a rule: suggest, never overwrite) | percent, money | external |
| `Brief Project Description` | `ProjectAttribute: Description` | trim | until edited |

Auto-create example rule = HPM's: stage in 3–6, status ≠ 2, value > $100,000, max 200 per run (§7.2).

## Appendix B — HPM BuildingConnected tables → PreconicAI

| HPM staging table | Canonical | PreconicAI |
|---|---|---|
| `Import_BC_Projects` (id, name, number, client, value, bidsDueAt, address …) | `ExtProject` | Link to an existing project (or create one) |
| `Import_BC_BidPackages` (name, number, estimatedCost, bidsDueAt, state) | `ExtBidPackage` | `Trade` (CSI via value map; estimated cost → budget) |
| `Import_BC_Invites` (bidder company, state, invitedAt) | `ExtBid` (state only) | `Bid` lane in state invited / bidding / declined |
| `Import_BC_Bids` (total, leveledTotal, submittedAt, revision, notes) | `ExtBid` | `Bid.BaseAmount`, posted state, notes |
| `Import_BC_BidAttachments` (name, signedUrl) | `ExtFile` | `Document` (proposal, Include in PDF on) |
| `Import_BC_Contacts` (company, office, address, qualification, stats) | `ExtPartner` / `ExtPartnerPerson` | `TradePartner`, `PartnerBranch`, `PartnerPerson` |
| `Import_BC_Changes` | — | Activity feed entries from `ExternalRecord` hash changes |
