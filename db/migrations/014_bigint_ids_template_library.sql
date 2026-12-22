-- Gridline v2 · migration 014 · every id is bigint, and a per-company template library like the original app's
--   * The last int / smallint id columns become bigint (StaffRole, Division, Branch, Activity, AccessRole, County,
--     CodeEdition, CodeGroup, WorkCode, BondBand, CompanyProfile and every column that points at them).
--     Views that read those columns are dropped and recreated around the change.
--   * Template library (was: Templates — Trade Scope / General Scope / Clarifications / Expenses), each company has its own:
--       trade scope  = ScopeKit + ScopeKitLine            (BidTradeTemplates / BidTradeItemTemplates)
--       general scope = RequirementSet (IsTemplate) + RequirementLine (BidQuoteChecklists / BidQuoteChecklistItems)
--       clarifications = QualificationSet + QualificationSetLine (ClarificationTemplates / Clarifications)
--       expenses     = CostKit + CostKitItem               (ExpenseTemplates / ExpenseCategories / ExpenseItems)
--     Every template gets a description, business unit, author, last change and RowRev; names are unique per company and type.
-- Safe to run more than once.
SET search_path = preconicai, public;

-- ---------------------------------------------------------------- 1. bigint ids
DO $$
DECLARE v record; col record; defs jsonb := '[]'::jsonb; d jsonb;
BEGIN
  IF NOT EXISTS (SELECT 1 FROM information_schema.columns ic JOIN information_schema.tables it USING (table_schema, table_name)
                 WHERE ic.table_schema = 'preconicai' AND it.table_type = 'BASE TABLE' AND ic.data_type IN ('integer', 'smallint') AND ic.column_name LIKE '%id') THEN
    RETURN;
  END IF;
  -- remember the views (oldest first, so ones built on others come back in order), then drop them
  FOR v IN SELECT c.oid, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
           WHERE n.nspname = 'preconicai' AND c.relkind = 'v' ORDER BY c.oid LOOP
    defs := defs || jsonb_build_object('name', v.relname, 'def', pg_get_viewdef(v.oid));
  END LOOP;
  FOR d IN SELECT * FROM jsonb_array_elements(defs) ORDER BY 1 DESC LOOP
    EXECUTE format('DROP VIEW IF EXISTS preconicai.%I CASCADE', d->>'name');
  END LOOP;
  FOR col IN SELECT ic.table_name, ic.column_name FROM information_schema.columns ic JOIN information_schema.tables it USING (table_schema, table_name)
           WHERE ic.table_schema = 'preconicai' AND it.table_type = 'BASE TABLE' AND ic.data_type IN ('integer', 'smallint') AND ic.column_name LIKE '%id'
           ORDER BY (ic.is_identity = 'YES') DESC LOOP
    EXECUTE format('ALTER TABLE preconicai.%I ALTER COLUMN %I TYPE bigint', col.table_name, col.column_name);
  END LOOP;
  FOR d IN SELECT * FROM jsonb_array_elements(defs) LOOP
    EXECUTE format('CREATE OR REPLACE VIEW preconicai.%I AS %s', d->>'name', d->>'def');
  END LOOP;
END $$;
-- identity sequences follow their column (int sequences would still stop at 2.1 billion)
DO $$ DECLARE s record; BEGIN
  FOR s IN SELECT format('%I.%I', sn.nspname, sc.relname) AS seq FROM pg_depend dep
           JOIN pg_class sc ON sc.oid = dep.objid AND sc.relkind = 'S' JOIN pg_namespace sn ON sn.oid = sc.relnamespace
           JOIN pg_sequence q ON q.seqrelid = sc.oid
           WHERE sn.nspname = 'preconicai' AND q.seqtypid <> 'bigint'::regtype LOOP
    EXECUTE format('ALTER SEQUENCE %s AS bigint', s.seq);
  END LOOP;
END $$;

-- ---------------------------------------------------------------- 2. template library columns
ALTER TABLE ScopeKit
  ADD COLUMN IF NOT EXISTS Description text,
  ADD COLUMN IF NOT EXISTS DivisionId  bigint REFERENCES Division ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS CreatedBy   bigint REFERENCES AppUser ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS CreatedAt   timestamptz NOT NULL DEFAULT now(),
  ADD COLUMN IF NOT EXISTS ChangedBy   bigint REFERENCES AppUser ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS RowRev      int NOT NULL DEFAULT 1;
ALTER TABLE ScopeKitLine
  ADD COLUMN IF NOT EXISTS SkipInAdjustments boolean NOT NULL DEFAULT false,
  ADD COLUMN IF NOT EXISTS Indent      smallint NOT NULL DEFAULT 0;

ALTER TABLE RequirementSet
  ADD COLUMN IF NOT EXISTS Description text,
  ADD COLUMN IF NOT EXISTS IsDefault   boolean NOT NULL DEFAULT false,      -- the checklist a new project starts from
  ADD COLUMN IF NOT EXISTS CreatedBy   bigint REFERENCES AppUser ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS CreatedAt   timestamptz NOT NULL DEFAULT now(),
  ADD COLUMN IF NOT EXISTS ChangedBy   bigint REFERENCES AppUser ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS RowRev      int NOT NULL DEFAULT 1;
ALTER TABLE RequirementLine
  ADD COLUMN IF NOT EXISTS SkipInAdjustments boolean NOT NULL DEFAULT false,
  ADD COLUMN IF NOT EXISTS Indent      smallint NOT NULL DEFAULT 0;

ALTER TABLE QualificationSet
  ADD COLUMN IF NOT EXISTS Description text,
  ADD COLUMN IF NOT EXISTS DivisionId  bigint REFERENCES Division ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS CreatedBy   bigint REFERENCES AppUser ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS CreatedAt   timestamptz NOT NULL DEFAULT now(),
  ADD COLUMN IF NOT EXISTS ChangedAt   timestamptz NOT NULL DEFAULT now(),
  ADD COLUMN IF NOT EXISTS ChangedBy   bigint REFERENCES AppUser ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS RowRev      int NOT NULL DEFAULT 1;
ALTER TABLE QualificationSetLine ALTER COLUMN SortOrder TYPE int;

ALTER TABLE CostKit
  ADD COLUMN IF NOT EXISTS Description text,
  ADD COLUMN IF NOT EXISTS DivisionId  bigint REFERENCES Division ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS CreatedBy   bigint REFERENCES AppUser ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS CreatedAt   timestamptz NOT NULL DEFAULT now(),
  ADD COLUMN IF NOT EXISTS ChangedAt   timestamptz NOT NULL DEFAULT now(),
  ADD COLUMN IF NOT EXISTS ChangedBy   bigint REFERENCES AppUser ON DELETE SET NULL,
  ADD COLUMN IF NOT EXISTS RowRev      int NOT NULL DEFAULT 1;
ALTER TABLE CostKitItem
  ADD COLUMN IF NOT EXISTS CsiCode     text,
  ADD COLUMN IF NOT EXISTS IsBillable  boolean NOT NULL DEFAULT true;
ALTER TABLE CostKitItem ALTER COLUMN SortOrder TYPE int;

-- a deleted trade scope template leaves the trades that used it alone
ALTER TABLE Trade DROP CONSTRAINT IF EXISTS trade_kitid_fkey;
ALTER TABLE Trade ADD CONSTRAINT trade_kitid_fkey FOREIGN KEY (KitId) REFERENCES ScopeKit ON DELETE SET NULL;

-- the oldest general scope template of each company stays the one new projects start from
UPDATE RequirementSet r SET IsDefault = true
WHERE r.IsTemplate AND NOT EXISTS (SELECT 1 FROM RequirementSet x WHERE x.CompanyId = r.CompanyId AND x.IsTemplate AND x.IsDefault)
  AND r.RequirementSetId = (SELECT min(x.RequirementSetId) FROM RequirementSet x WHERE x.CompanyId = r.CompanyId AND x.IsTemplate);

-- ---------------------------------------------------------------- 3. names unique per company and type (case-insensitive)
-- existing duplicates get " (2)", " (3)" … first
UPDATE ScopeKit k SET KitName = k.KitName || ' (' || d.n || ')'
FROM (SELECT KitId, row_number() OVER (PARTITION BY CompanyId, lower(KitName) ORDER BY KitId) AS n FROM ScopeKit) d WHERE d.KitId = k.KitId AND d.n > 1;
UPDATE RequirementSet r SET SetName = r.SetName || ' (' || d.n || ')'
FROM (SELECT RequirementSetId, row_number() OVER (PARTITION BY CompanyId, lower(SetName) ORDER BY RequirementSetId) AS n FROM RequirementSet WHERE IsTemplate) d
WHERE d.RequirementSetId = r.RequirementSetId AND d.n > 1;
UPDATE QualificationSet s SET SetName = s.SetName || ' (' || d.n || ')'
FROM (SELECT QualificationSetId, row_number() OVER (PARTITION BY CompanyId, lower(SetName) ORDER BY QualificationSetId) AS n FROM QualificationSet) d WHERE d.QualificationSetId = s.QualificationSetId AND d.n > 1;
UPDATE CostKit k SET KitName = k.KitName || ' (' || d.n || ')'
FROM (SELECT CostKitId, row_number() OVER (PARTITION BY CompanyId, lower(KitName) ORDER BY CostKitId) AS n FROM CostKit) d WHERE d.CostKitId = k.CostKitId AND d.n > 1;

DROP INDEX IF EXISTS UxQualificationSetName;
CREATE UNIQUE INDEX IF NOT EXISTS UxScopeKitName         ON ScopeKit (CompanyId, lower(KitName));
CREATE UNIQUE INDEX IF NOT EXISTS UxRequirementSetName   ON RequirementSet (CompanyId, lower(SetName)) WHERE IsTemplate;
CREATE UNIQUE INDEX IF NOT EXISTS UxQualificationSetName ON QualificationSet (CompanyId, lower(SetName));
CREATE UNIQUE INDEX IF NOT EXISTS UxCostKitName          ON CostKit (CompanyId, lower(KitName));
CREATE INDEX IF NOT EXISTS IxScopeKitLineKit ON ScopeKitLine (KitId, SortKey);
CREATE INDEX IF NOT EXISTS IxRequirementLineSet ON RequirementLine (RequirementSetId, SortKey);
CREATE INDEX IF NOT EXISTS IxCostKitItemKit ON CostKitItem (CostKitId, SortOrder);
CREATE INDEX IF NOT EXISTS IxQualificationSetLineSet ON QualificationSetLine (QualificationSetId, SortOrder);

INSERT INTO SchemaChange (ChangeNo, ChangeName) VALUES (14, 'Every id is bigint; per-company template library (trade scope, general scope, clarifications, expenses)') ON CONFLICT (ChangeNo) DO NOTHING;
