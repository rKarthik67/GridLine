## Title
Template library — List, filters, new, copy and delete

### Summary
One list of the company's templates of every type, like the original Templates page: tabs All / Trade scope / General scope / Clarifications / Expenses with counts, search, business unit and author filters, rows per page, and New / Copy / Delete.

### User story
As a company administrator, I want all of my company's templates in one place so I can find, add, copy and remove them.

### Acceptance criteria
- [ ] Administrators only; every template belongs to one company (CompanyId) and other companies get 404.
- [ ] Columns: Type badge, Business unit (Any when none), Trade scope (CSI code + title for trade scope, bid section for expenses), Template name with default/inactive tags and line count, Author, Updated (date · person), Open / Copy / Delete.
- [ ] Search matches name, business unit, author, CSI code, description; Business unit filter has All / Any (none set) / each unit; Author filter is free text.
- [ ] Rows per page 15 / 30 / 50 / 100 with previous / next.
- [ ] New template → pick a type → empty editor with 10 blank rows.
- [ ] Copy asks for a new name (suggests "(copy)", "(copy 2)" …) and opens the copy.
- [ ] Delete asks first; projects that used the template keep their own copy.

### Technical spec
**Frontend:** `web/src/pages/admin/TemplateLibrary.tsx` (Administration → Template library, `data-was="Templates"`), shown above the Precon tasks list.

**Backend:** `GET /api/admin/template-library` → `{ items, divisions }`; `POST /api/admin/template-library/{kind}` with `copyFromId`; `DELETE /api/admin/template-library/{kind}/{id}`.

**Database:** ScopeKit, RequirementSet (IsTemplate), QualificationSet, CostKit — all with CompanyId, Description, DivisionId, CreatedBy, ChangedAt, ChangedBy, RowRev (migration 014). Names unique per company and type, case-insensitive.

### Dependencies
Architecture.md (Work, Access).

### Notes / edge cases
- kind = trade-scope | general-scope | clarifications | expenses.
- Deleting a trade scope template clears Trade.KitId (ON DELETE SET NULL).
