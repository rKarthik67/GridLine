"""
Works out, for one chat turn, which project/version/page/trade the user is looking at --
with real names, not just ids -- so the model knows "this project" means
"Harborview Mixed-Use Tower (EST-26100), v1, Scope match".

The browser sends ids in `context` ({projectId, versionId, versionNo, page, tradeId}).
Ids from the browser are only hints: the project is looked up through the .NET API with
the user's own token (GET /ai/projects/{id}/summary), so a project the user can't open
simply resolves to "no project" -- nothing about it reaches the prompt.

Also builds in-app links (`/p/{projectNo}/v/{versionNo}/{page}`) for citations, and the
default ids tools fall back to when the model leaves them out.
"""
from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any

# Page keys -> labels, same as web/src/app/pages.ts (PROJECT_PAGES).
PAGE_LABELS: dict[str, str] = {
    "profile": "Project profile",
    "crew-plan": "Crew plan",
    "precon-services": "Precon services",
    "overheads": "Project overheads",
    "bid-board": "Bid board",
    "scope-match": "Scope match",
    "base-requirements": "Base requirements",
    "price-roll-up": "Price roll-up",
    "alternates": "Alternates & VE",
    "allowances": "Allowances",
    "unit-prices": "Unit prices",
}

# Tool -> the page that shows the same numbers (for citation links).
TOOL_PAGES: dict[str, str] = {
    "get_project_summary": "profile",
    "get_price_rollup": "price-roll-up",
    "get_bid_board": "bid-board",
    "get_trade_summary": "scope-match",
    "get_trade_scope": "scope-match",
    "get_alternates": "alternates",
    "get_allowances": "allowances",
    "get_unit_prices": "unit-prices",
    "get_crew_plan": "crew-plan",
    "get_precon": "precon-services",
    "get_overheads": "overheads",
}


def _int(value: Any) -> int | None:
    try:
        return int(value) if value is not None and value != "" else None
    except (TypeError, ValueError):
        return None


@dataclass
class ProjectContext:
    project_id: int | None = None
    project_no: str | None = None
    project_name: str | None = None
    stage: str | None = None
    client: str | None = None
    location: str | None = None
    version_id: int | None = None
    version_no: int | None = None
    version_label: str | None = None
    page: str | None = None
    trade_id: int | None = None
    trade_name: str | None = None
    summary: dict | None = None
    resolved: bool = False
    note: str | None = None  # why a requested project couldn't be used
    extra: dict = field(default_factory=dict)

    # ------------------------------------------------------------------ text for the prompt
    def describe(self) -> str | None:
        """One line for the system prompt, e.g.
        'project Harborview Mixed-Use Tower (EST-26100, projectId=10) · version v1 "Base bid" (versionId=21) · page Scope match · trade 09 21 16 Drywall (tradeId=379)'."""
        if not self.resolved:
            return None
        parts = [f"project {self.project_name} ({self.project_no}, projectId={self.project_id})"]
        if self.version_id:
            v = f"version v{self.version_no}" if self.version_no else "version"
            if self.version_label:
                v += f' "{self.version_label}"'
            parts.append(f"{v} (versionId={self.version_id})")
        if self.page:
            parts.append(f"page {PAGE_LABELS.get(self.page, self.page)}")
        if self.trade_id:
            t = f"trade {self.trade_name}" if self.trade_name else "trade"
            parts.append(f"{t} (tradeId={self.trade_id})")
        return " \u00b7 ".join(parts)

    def facts(self) -> str | None:
        """Short header facts (stage, client, city) -- safe to state, they're identity not numbers."""
        if not self.resolved:
            return None
        bits = []
        if self.stage:
            bits.append(f"stage {self.stage}")
        if self.client:
            bits.append(f"client {self.client}")
        if self.location:
            bits.append(self.location)
        return ", ".join(bits) or None

    def status_text(self) -> str:
        if not self.resolved:
            return "Looking into your question"
        where = PAGE_LABELS.get(self.page or "", None)
        text = f"Looking at {self.project_name}"
        if where:
            text += f" \u00b7 {where}"
        if self.trade_name:
            text += f" \u00b7 {self.trade_name}"
        return text

    # ------------------------------------------------------------------ links
    def page_url(self, page: str, trade_id: int | None = None) -> str | None:
        if not (self.resolved and self.project_no and self.version_no):
            return None
        url = f"/p/{self.project_no}/v/{self.version_no}/{page}"
        if trade_id and page == "scope-match":
            url += f"?trade={trade_id}"
        return url

    def citation_for_tool(self, tool: str, args: dict) -> dict | None:
        """A link to the screen that shows what the tool returned -- only when the tool was
        run against the version the user is on (otherwise we don't know the version number)."""
        page = TOOL_PAGES.get(tool)
        if not page or not self.resolved:
            return None
        vid = _int(args.get("versionId"))
        pid = _int(args.get("projectId"))
        if vid is not None and vid != self.version_id:
            return None
        if pid is not None and pid != self.project_id:
            return None
        trade_id = _int(args.get("tradeId"))
        url = self.page_url(page, trade_id)
        if not url:
            return None
        label = PAGE_LABELS.get(page, page)
        if trade_id and trade_id == self.trade_id and self.trade_name:
            label += f" \u00b7 {self.trade_name}"
        return {"label": label, "url": url}

    # ------------------------------------------------------------------ tool defaults
    def defaults(self) -> dict[str, int]:
        d: dict[str, int] = {}
        if self.resolved and self.project_id:
            d["projectId"] = self.project_id
        if self.resolved and self.version_id:
            d["versionId"] = self.version_id
        if self.resolved and self.trade_id:
            d["tradeId"] = self.trade_id
        return d


async def resolve(api_client, context: dict | None) -> ProjectContext:
    """Look the project (and trade) up through the API as the user. Never raises."""
    ctx = context or {}
    pc = ProjectContext(page=(ctx.get("page") or None))
    project_id = _int(ctx.get("projectId"))
    if project_id is None:
        return pc

    summary = await api_client.get(f"/ai/projects/{project_id}/summary")
    if not isinstance(summary, dict) or "error" in summary:
        pc.note = "The project open in the app couldn't be loaded for this user (no access, or it no longer exists)."
        return pc

    pc.resolved = True
    pc.summary = summary
    pc.project_id = project_id
    pc.project_no = summary.get("projectNo")
    pc.project_name = summary.get("projectName")
    pc.stage = summary.get("stage")
    pc.client = summary.get("clientName")
    city, state = summary.get("city"), summary.get("stateCode")
    pc.location = ", ".join(x for x in (city, state) if x) or None

    primary = summary.get("version") or {}
    version_id = _int(ctx.get("versionId"))
    version_no = _int(ctx.get("versionNo"))
    if version_id is None or version_id == _int(primary.get("versionId")):
        pc.version_id = _int(primary.get("versionId"))
        pc.version_no = _int(primary.get("versionNo"))
        pc.version_label = primary.get("versionLabel")
    else:
        # A non-primary version is open. Its numbers are checked by every tool call anyway
        # (the API refuses versions outside the user's reach); the browser's versionNo is
        # only used to build links.
        pc.version_id = version_id
        pc.version_no = version_no
        pc.version_label = ctx.get("versionLabel") or None

    trade_id = _int(ctx.get("tradeId"))
    if trade_id is not None:
        trade = await api_client.get(f"/ai/trades/{trade_id}/summary")
        if isinstance(trade, dict) and "error" not in trade:
            pc.trade_id = trade_id
            csi, name = trade.get("csiCode"), trade.get("tradeName")
            pc.trade_name = " ".join(x for x in (csi, name) if x) or None
    return pc
