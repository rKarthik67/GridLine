## Title
Template library — Template editor

### Summary
Edit a template's header and lines in one screen and save them together (RowRev checked), like the original's form + grid.

### User story
As an administrator, I want to build a template the way I build a trade's scope: type or paste lines, add headers, indent, set desired scope.

### Acceptance criteria
- [ ] Header: Template name *, Business unit (Any or one of the company's units), Description; trade scope: CSI code * (must be a known code); expenses: Bid section * (Project overheads or Precon services); trade scope / clarifications: Active toggle; general scope: "New projects start from this one" (one per company); expenses: "Add to every new project".
- [ ] Lines in a spreadsheet grid (copy / paste with Excel, fill handle, drag the # column to reorder). Columns: trade scope — Item, Desired scope, Excluded from adj.; general scope — Section, Description, Desired scope, Excluded from adj.; clarifications — Type, Clarification; expenses — Category, Expense, CSI code, Qty, Unit, Rate, Total, Billable.
- [ ] Right-click: Insert row / 10 / 50 / above, Insert header row, Change to header / normal row, Move up / down, Indent Right / Left, Exclude from / Include in Adjustments, Desired: Included / Excluded / Price / Text, Type: Assumption / Exclusion / Qualification, Delete.
- [ ] Tick rows (first column) for bulk Indent left / right and Delete.
- [ ] Search filters the visible lines; Copy from template adds another template's lines to the end or replaces them all.
- [ ] Unsaved changes tag; leaving asks Keep editing / Discard / Save. Blank lines are dropped on save.
- [ ] Rows grow to show long text (DataGrid autoHeight).

### Technical spec
**Frontend:** `web/src/pages/admin/TemplateLibrary.tsx` (Administration → Template library, `data-was="Templates"`), shown above the Precon tasks list. Component `TemplateEditor`, `CopyFrom`.

**Backend:** `GET /api/admin/template-library/{kind}/{id}` → `{ template, lines }`; `PUT /api/admin/template-library/{kind}/{id}` `{ name, description, divisionId, csiCode, area, isActive, isDefault, rowRev, lines[] }` (replaces all lines); 409 on a duplicate name or a stale rowRev.

**Database:** ScopeKitLine and RequirementLine gain SkipInAdjustments and Indent; CostKitItem gains CsiCode and IsBillable.

### Dependencies
Ticket 01.

### Notes / edge cases
- At most 5,000 lines; units must be the company's units of measure.
- Editing a general scope template first gives every project version still reading it its own copy, so projects never change.
