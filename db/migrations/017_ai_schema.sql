-- PreconicAI · migration 017 · AI chat: pgvector + the `ai` schema (chunks, chat history, usage),
-- Company.AiEnabled, feature.ai, the ai.use capability for every existing role, and the preconic_ai
-- database role used only by the preconic-ai Python service and its worker (read/write on schema `ai`,
-- read-only on the specific preconicai-schema tables the worker indexes).
-- See docs/08-preconic-ai-rag-plan.md §7 for the design this follows.

CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;  -- public, so the preconic_ai role finds the vector type

CREATE SCHEMA IF NOT EXISTS ai;

-- ---------------------------------------------------------------- 17.1 knowledge chunks
CREATE TABLE IF NOT EXISTS ai.chunk (
  chunk_id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  corpus        text   NOT NULL CHECK (corpus IN ('product','company')),
  company_id    bigint,                           -- NULL only for corpus = 'product'
  project_id    bigint,                           -- NULL = company-wide (templates, partners)
  version_id    bigint,
  source_type   text   NOT NULL,                  -- 'doc','code','schema','vocab','scope_line','clarification','note','document','template'
  source_key    text   NOT NULL,                  -- e.g. 'ScopeLine:1234', 'Document:88#p3', 'app md/ScopeMatch/03.md'
  title         text,
  url           text,
  content       text   NOT NULL,
  content_hash  text   NOT NULL,
  embedding     vector(768) NOT NULL,              -- BAAI/bge-base-en-v1.5 via fastembed
  tsv           tsvector GENERATED ALWAYS AS (to_tsvector('english', coalesce(title,'') || ' ' || content)) STORED,
  updated_at    timestamptz NOT NULL DEFAULT now(),
  CHECK ((corpus = 'product') = (company_id IS NULL)),
  UNIQUE (corpus, company_id, source_key)
);
CREATE INDEX IF NOT EXISTS ix_chunk_vec   ON ai.chunk USING hnsw (embedding vector_cosine_ops);
CREATE INDEX IF NOT EXISTS ix_chunk_tsv   ON ai.chunk USING gin (tsv);
CREATE INDEX IF NOT EXISTS ix_chunk_scope ON ai.chunk (company_id, project_id);

-- ---------------------------------------------------------------- 17.2 ingestion bookkeeping
CREATE TABLE IF NOT EXISTS ai.ingest_cursor (
  name text PRIMARY KEY, last_event_id bigint NOT NULL DEFAULT 0, updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS ai.ingest_run (
  run_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, kind text NOT NULL, started_at timestamptz NOT NULL DEFAULT now(),
  finished_at timestamptz, chunks_added int, chunks_updated int, chunks_deleted int, error text
);

-- ---------------------------------------------------------------- 17.3 chat
CREATE TABLE IF NOT EXISTS ai.chat_session (
  session_id   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id   bigint NOT NULL, user_id bigint NOT NULL, project_id bigint,
  title        text, pinned boolean NOT NULL DEFAULT false,
  created_at   timestamptz NOT NULL DEFAULT now(), updated_at timestamptz NOT NULL DEFAULT now(), archived_at timestamptz
);
CREATE TABLE IF NOT EXISTS ai.chat_message (
  message_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  session_id   uuid NOT NULL REFERENCES ai.chat_session ON DELETE CASCADE,
  role         text NOT NULL CHECK (role IN ('user','assistant')),
  content      text NOT NULL, citations jsonb, context jsonb,
  created_at   timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS ai.tool_call (
  tool_call_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  message_id   bigint REFERENCES ai.chat_message ON DELETE CASCADE,
  tool         text NOT NULL, args jsonb, status int, duration_ms int, result_chars int, error text,
  created_at   timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_chat_session_company ON ai.chat_session (company_id, user_id, updated_at DESC);
CREATE INDEX IF NOT EXISTS ix_chat_message_session  ON ai.chat_message (session_id, created_at);

-- ---------------------------------------------------------------- 17.4 usage and feedback
CREATE TABLE IF NOT EXISTS ai.usage (
  usage_id     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  company_id   bigint NOT NULL, user_id bigint NOT NULL, message_id bigint,
  model        text NOT NULL, input_tokens int, output_tokens int, cost_usd numeric(10,5),
  created_at   timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS ai.feedback (
  message_id   bigint PRIMARY KEY REFERENCES ai.chat_message ON DELETE CASCADE,
  user_id      bigint NOT NULL, rating smallint CHECK (rating IN (-1, 1)), comment text,
  created_at   timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_usage_company ON ai.usage (company_id, created_at);

-- ---------------------------------------------------------------- 17.5 PreconicAI-side additions
ALTER TABLE preconicai.Company ADD COLUMN IF NOT EXISTS AiEnabled boolean NOT NULL DEFAULT false;

INSERT INTO preconicai.Setting (SettingKey, SettingName, Note, SettingValue) VALUES
  ('feature.ai', 'AI chat (preview)', 'Preconic Assistant: RAG chat over product docs and the open project, phase 1', 'false')
ON CONFLICT (SettingKey) DO NOTHING;

-- ai.use: on for every existing role by default (D8) — admins already have it implicitly via the '*' capability.
INSERT INTO preconicai.RoleGrant (RoleId, Capability)
SELECT RoleId, 'ai.use' FROM preconicai.AccessRole
ON CONFLICT (RoleId, Capability) DO NOTHING;

-- ---------------------------------------------------------------- 17.6 preconic_ai role (used only by preconic-ai / ai-worker)
-- The placeholder password below MUST be rotated before the ai/ai-worker containers are deployed:
--   ALTER ROLE preconic_ai WITH PASSWORD '<the same value as the AI_DB_PASSWORD env var>';
-- Mirrors how the main `preconicai` role's password is only ever set via POSTGRES_PASSWORD at deploy time,
-- never committed to a SQL file.
DO $$ BEGIN
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'preconic_ai') THEN
    CREATE ROLE preconic_ai WITH LOGIN PASSWORD 'change-me-set-via-AI_DB_PASSWORD' NOSUPERUSER NOCREATEDB NOCREATEROLE;
  END IF;
END $$;

-- current_database(), not a fixed name: an existing install keeps its original database name.
DO $$ BEGIN EXECUTE format('GRANT CONNECT ON DATABASE %I TO preconic_ai', current_database()); END $$;

GRANT USAGE, CREATE ON SCHEMA ai TO preconic_ai;
GRANT ALL ON ALL TABLES IN SCHEMA ai TO preconic_ai;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA ai TO preconic_ai;
ALTER DEFAULT PRIVILEGES IN SCHEMA ai GRANT ALL ON TABLES TO preconic_ai;
ALTER DEFAULT PRIVILEGES IN SCHEMA ai GRANT USAGE, SELECT ON SEQUENCES TO preconic_ai;

-- Read-only on the specific preconicai-schema tables the worker indexes for the company corpus (§8.2) —
-- nothing else (no AppUser, Session/LoginToken, passwords, personal data).
GRANT USAGE ON SCHEMA preconicai TO preconic_ai;
GRANT SELECT ON
  preconicai.Company, preconicai.Project, preconicai.ProjectVersion, preconicai.Trade,
  preconicai.ScopeLine, preconicai.ScopeAnswer, preconicai.Bid,
  preconicai.Qualification, preconicai.QualificationSet, preconicai.QualificationSetLine,
  preconicai.TeamMember, preconicai.Document,
  preconicai.ScopeKit, preconicai.ScopeKitLine, preconicai.RequirementSet, preconicai.RequirementLine,
  preconicai.CostKit, preconicai.CostKitItem,
  preconicai.TradePartner, preconicai.PartnerBranch, preconicai.PartnerPerson,
  preconicai.ActivityEvent
TO preconic_ai;

INSERT INTO preconicai.SchemaChange (ChangeNo, ChangeName) VALUES (17, 'AI chat: pgvector, ai schema, Company.AiEnabled, feature.ai, ai.use, preconic_ai role') ON CONFLICT (ChangeNo) DO NOTHING;
