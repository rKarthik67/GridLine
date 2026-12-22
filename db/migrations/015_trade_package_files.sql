-- Gridline v2 · migration 015 · trade package PDF attachments, like the original's Files → "Include in PDF"
-- A trade's PDF files can be appended to the Trade Package PDF in the order the team sets.
-- Safe to run more than once.
SET search_path = preconicai, public;

ALTER TABLE Document
  ADD COLUMN IF NOT EXISTS ForExport boolean NOT NULL DEFAULT false,   -- append to the Trade Package PDF
  ADD COLUMN IF NOT EXISTS SortOrder int;                              -- order inside the package (then upload time)

-- PDFs already on a trade are included, as the original does for most files
UPDATE Document SET ForExport = true
WHERE TradeId IS NOT NULL AND lower(FileName) LIKE '%.pdf' AND NOT ForExport
  AND NOT EXISTS (SELECT 1 FROM SchemaChange WHERE ChangeNo = 15);

CREATE INDEX IF NOT EXISTS IxDocumentTrade ON Document (TradeId, SortOrder) WHERE TradeId IS NOT NULL;

INSERT INTO SchemaChange (ChangeNo, ChangeName) VALUES (15, 'Trade package PDF attachments: Document.ForExport and SortOrder') ON CONFLICT (ChangeNo) DO NOTHING;
