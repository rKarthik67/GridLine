-- PreconicAI · migration 016 · Gridline → PreconicAI rename: the gridline schema becomes preconicai.
-- Idempotent: no-op on a database that was never on schema gridline (e.g. a brand-new install, which 001 now creates as preconicai directly).
DO $$ BEGIN
  IF EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'gridline') THEN
    ALTER SCHEMA gridline RENAME TO preconicai;
  END IF;
END $$;

INSERT INTO preconicai.SchemaChange (ChangeNo, ChangeName) VALUES (16, 'Rename schema gridline to preconicai') ON CONFLICT (ChangeNo) DO NOTHING;
