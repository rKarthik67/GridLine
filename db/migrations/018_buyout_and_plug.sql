-- PreconicAI · migration 018 · Buyout (procurement analysis) and plug, as in HPM.
--   * Bid.BuyoutSavings: each bidder's "Anticipated Buy Savings ($)" typed in Scope match
--     (HPM: BidTradeItems RowType 'BuyOut' rows under PROCUREMENT ANALYSIS). The % and the
--     "Anticipated Contract Amount" are calculated from it.
--   * Trade.BuyoutSavings / Trade.AnticipatedValue: the picked bid's buyout, stored by the recalc
--     (HPM: BidTrades.BuyOutValue / BuyOutAnticipated). Trade.BuyoutPct now means savings ÷ carried × 100
--     (HPM: BuyOutPC) instead of the budget variance %.
--   * A plug above zero now replaces the picked bid as the trade's value (HPM: sp_calcBidQuoteTotals),
--     so every trade is flagged for recalculation; the API recalculates flagged versions at start-up.
-- Safe to run more than once.
SET search_path = preconicai, public;

ALTER TABLE Bid
  ADD COLUMN IF NOT EXISTS BuyoutSavings numeric(19,2);           -- anticipated buy savings ($), per bidder

ALTER TABLE Trade
  ADD COLUMN IF NOT EXISTS BuyoutSavings numeric(19,2),           -- picked bid's savings (moved by plug/adjustment, like HPM)
  ADD COLUMN IF NOT EXISTS AnticipatedValue numeric(19,2);        -- carried value − buyout savings (anticipated contract value)

-- Fix left over from the Gridline → PreconicAI rename (016): ALTER SCHEMA ... RENAME doesn't rewrite function
-- bodies, so on a renamed database this trigger still read gridline.ProjectVersion / gridline.Trade and every
-- new trade or bid failed with 'relation "gridline.projectversion" does not exist'.
CREATE OR REPLACE FUNCTION SetProjectId() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF TG_TABLE_NAME = 'trade' THEN
    SELECT v.ProjectId INTO NEW.ProjectId FROM preconicai.ProjectVersion v WHERE v.VersionId = NEW.VersionId;
  ELSE
    SELECT t.ProjectId INTO NEW.ProjectId FROM preconicai.Trade t WHERE t.TradeId = NEW.TradeId;
  END IF;
  RETURN NEW;
END $$;

-- Recalculate everything once under the new rules (BuyoutPct changes meaning; plug now overrides a picked bid).
UPDATE Trade SET NeedsRecalc = true
WHERE ArchivedAt IS NULL
  AND NOT EXISTS (SELECT 1 FROM SchemaChange WHERE ChangeNo = 18);

INSERT INTO SchemaChange (ChangeNo, ChangeName) VALUES (18, 'Buyout savings per bid (procurement analysis); plug replaces the picked bid') ON CONFLICT (ChangeNo) DO NOTHING;
