## Title
Template library — How projects use the templates

### Summary
Templates feed projects exactly where they did before, now carrying the new fields.

### User story
As an estimator, I want a project to start from my company's templates and pick more of them later.

### Acceptance criteria
- [ ] New project: general scope from the default template (else the oldest); expense templates ticked "Add to every new project" are copied into Project overheads / Precon services, with CSI code and Billable.
- [ ] Scope match → Apply scope kit: trade scope lines with desired scope, indent and excluded-from-adjustments.
- [ ] Base requirements → apply a checklist template: lines with indent and excluded-from-adjustments, pushed to every trade.
- [ ] Scope match → Qualifications → Add from set: active clarification templates.
- [ ] Project overheads / Precon services → copy an expense template.

### Technical spec
**Frontend:** Existing pages (ScopeMatch, BaseRequirements, Costs).

**Backend:** ProjectEndpoints.ApplyDefaultCostKits, ScopeEndpoints.ApplyKit, ScopeExtrasEndpoints (apply-template, OwnSet), TeamEndpoints costs/apply-kit, ImportService.

**Database:** ScopeLine.SkipInAdjustments / Indent copied from the template lines.

### Dependencies
Tickets 01–02.

### Notes / edge cases
- Same behaviour as before for templates made before migration 014 (new fields default to off / 0).
