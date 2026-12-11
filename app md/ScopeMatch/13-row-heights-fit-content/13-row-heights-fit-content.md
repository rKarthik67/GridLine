## Title
Scope match — Rows grow to fit their content

### Summary
Every cell shows all of its text: long scope items, text answers in the lanes, notes. The tallest cell in a row sets that row's height.

### User story
As an estimator, I want to read a whole scope line and a whole bidder answer without opening it.

### Acceptance criteria
- [ ] Rows start at the normal height and grow only when a cell's text needs more lines; every column counts, not only Scope item.
- [ ] Heights follow column widths, including after a column is resized.
- [ ] Indent, lock icon, gap / Allowance / not-in-adj. tags are allowed for when working out the wrap.

### Technical spec
**Frontend:** `web/src/components/DataGrid.tsx` `autoHeight` (RevoGrid rowDefinitions from canvas text metrics, cached per word); used by Scope match and the template editor.

**Backend:** —

**Database:** —

### Dependencies
01-scope-item-answer-grid.

### Notes / edge cases
- Number columns never wrap.
- Row sizes are only re-applied when they actually change, so typing in the grid is not interrupted.
