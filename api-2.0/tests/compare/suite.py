"""Calls every API route on both servers and compares the answers.

    python suite.py [http://localhost:5080] [http://localhost:5081]

Run each server against its own fresh copy of the same database (see README.md in this folder).
The suite changes data (adds trades, bids, lines ...), so make fresh copies before each run.
"""
import io
import os
import sys
import time
import zipfile
from pathlib import Path

from dual import Dual, find

A = sys.argv[1] if len(sys.argv) > 1 else "http://localhost:5080"
B = sys.argv[2] if len(sys.argv) > 2 else "http://localhost:5081"
# the admin user to sign in as (an administrator of the company that owns project EST-24031)
EMAIL = os.environ.get("COMPARE_EMAIL", "k.raman@northshore.example")
PASSWORD = os.environ.get("COMPARE_PASSWORD", "Demo@123")
d = Dual(A, B)
first = lambda j: j[0]  # noqa: E731


def section(t):
    print(f"\n== {t}")


FIX = Path(__file__).with_name("fixtures")


def quote_pdf() -> bytes:
    return (FIX / "quote.pdf").read_bytes()


def tiny_pdf() -> bytes:
    return (b"%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj 2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj "
            b"3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>endobj "
            b"4 0 obj<</Length 44>>stream\nBT /F1 12 Tf 20 100 Td (Base bid 125000) Tj ET\nendstream endobj "
            b"5 0 obj<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF")


# ------------------------------------------------------------------ health, sign-in, lookups
section("health and sign-in")
d.call("GET", "/health", auth=False)
d.call("GET", "/health/live", auth=False)
d.call("GET", "/config", auth=False)
d.call("POST", "/auth/login", {"email": EMAIL, "password": "wrong"}, auth=False, expect=401)
d.call("POST", "/auth/login", {"email": "nobody"}, auth=False)
d.call("POST", "/auth/login", "not an object", auth=False)
d.login(EMAIL, PASSWORD)
d.call("GET", "/me")
d.call("GET", "/me", auth=False, expect=401)
d.call("GET", "/lookups")
d.call("GET", "/partners")
d.call("GET", "/features")
d.call("GET", "/benchmarks")
d.call("GET", "/benchmarks?csi=03%2031%2000")
d.call("GET", "/per-diem/places?q=bos")
d.call("GET", "/per-diem/places?state=MA")
d.call("GET", "/no/such/route", expect=404)
d.call("GET", "/auth/sessions")

# ------------------------------------------------------------------ portfolio and projects
section("portfolio, projects, versions")
d.call("GET", "/projects")
d.call("GET", "/projects?search=medical&stage=bidding")
d.call("GET", "/projects/EST-24031", route="/projects/{no}")
d.call("GET", "/projects/NOPE-1", route="/projects/{no}", expect=404)
d.call("PUT", "/projects/1/favourite", {"isFavourite": True})
d.call("PUT", "/projects/1/favourite", {"isFavourite": False})
newp = d.call("POST", "/projects", {"projectName": "Compare Test Clinic", "stage": "bidding", "clientName": "Mirror Health",
                                    "projectType": "healthcare", "city": "Boston"},
              save={"pid": lambda j: j["projectId"]})
d.call("POST", "/projects", {"projectName": ""})
pid = d.a.vars.get("pid")
proj = d.call("GET", "/projects", save={})
d.call("PATCH", f"/projects/{pid}", {"clientName": "Mirror Health Group", "city": "Cambridge"}, route="/projects/{id}")
d.call("GET", f"/projects/{pid}/versions", route="/projects/{id}/versions",
       save={"pvid": lambda j: j[0]["versionId"]})
pvid = d.a.vars.get("pvid")
d.call("POST", f"/projects/{pid}/versions", {"fromVersionId": pvid, "versionLabel": "Alt B"}, route="/projects/{id}/versions",
       save={"vid2": lambda j: j.get("versionId") or j["version"]["versionId"]})
vid2 = d.a.vars.get("vid2")
d.call("PATCH", f"/versions/{vid2}", {"versionLabel": "Alt B (value)", "grossArea": 42000, "buildMonths": 14, "feePct": 3.5},
       route="/versions/{id}")
d.call("POST", f"/versions/{vid2}/primary", route="/versions/{id}/primary")
d.call("POST", f"/versions/{pvid}/primary", route="/versions/{id}/primary")
d.call("GET", f"/versions/compare?a=1&b=2", route="/versions/compare")
d.call("GET", "/versions/compare?a=1", route="/versions/compare")
d.call("GET", "/versions/compare?a=1&b=xyz", route="/versions/compare")
d.call("GET", "/versions/abc/zones", route="/versions/{id}/zones")
d.call("PATCH", "/trades/21", None, route="/trades/{id}",
       known="no JSON body and no Content-Type: the first API answers 404 'No such API endpoint', 2.0 answers 415 Unsupported Media Type")
d.call("PATCH", "/trades/21", {"adjustment": "lots"}, route="/trades/{id}")
d.call("PATCH", "/trades/21", [1, 2], route="/trades/{id}")
d.call("GET", "/versions/2/zones")
d.call("PUT", f"/versions/{pvid}/zones", {"zones": [
    {"zoneCode": "A", "zoneName": "Clinic", "floorArea": 30000, "defaultShare": 75},
    {"zoneCode": "B", "zoneName": "Parking", "floorArea": 10000, "defaultShare": 25}], "grossArea": 40000},
    route="/versions/{id}/zones")
d.call("GET", f"/versions/{pvid}/zones", route="/versions/{id}/zones")
d.call("GET", "/versions/2/markups")
d.call("PUT", f"/versions/{pvid}/markups", [{"code": "fee", "ratePct": 3.25}, {"code": "bond", "ratePct": 1.1}],
       route="/versions/{id}/markups")
d.call("GET", "/projects/1/members")
d.call("PUT", f"/projects/{pid}/members", [{"userId": 1, "access": "owner"}, {"userId": 2, "access": "editor"}, {"userId": 3, "access": "viewer"}],
       route="/projects/{id}/members")
d.call("GET", "/projects/1/activity")
d.call("GET", "/projects/1/activity?before=999999")
d.call("GET", "/projects/1/presence")
# Copy project fails in both APIs (409 versiontask_pkey): CreateProject already adds the default precon
# tasks, then Versions.CopyContent inserts the source version's tasks again. Same bug in both.
d.call("POST", f"/projects/1/copy", {"versionId": 2, "projectName": "Riverside copy"}, route="/projects/{id}/copy")

# ------------------------------------------------------------------ bid board
section("bid board")
d.call("GET", "/versions/2/bid-board")
d.call("GET", "/versions/99999/bid-board", expect=404)
d.call("GET", "/trades/21")
d.call("POST", f"/versions/{pvid}/trades", {"csiCode": "09 91 00", "tradeName": "Painting", "budgetValue": 85000},
       route="/versions/{id}/trades", save={"tid": lambda j: j["trade"]["tradeId"]})
d.call("POST", f"/versions/{pvid}/trades", {"csiCode": "26 05 00", "tradeName": "Electrical"},
       route="/versions/{id}/trades", save={"tid2": lambda j: j["trade"]["tradeId"]})
d.call("POST", f"/versions/{pvid}/trades", {}, route="/versions/{id}/trades")
tid = d.a.vars.get("tid")
tid2 = d.a.vars.get("tid2")
d.call("PATCH", f"/trades/{tid}", {"tradeName": "Painting & coatings", "teamNote": "check primer"}, route="/trades/{id}")
d.call("PATCH", f"/trades/{tid}", {"rowRev": 1}, route="/trades/{id}")
d.call("PATCH", f"/trades/{tid}", {"tradeName": "   "}, route="/trades/{id}")
d.call("POST", f"/trades/{tid}/bids", {"bidderName": "Brushworks LLC", "baseAmount": 91000, "state": "posted"},
       route="/trades/{id}/bids", save={"bid1": lambda j: j["trade"]["bids"][-1]["bidId"]})
d.call("POST", f"/trades/{tid}/bids", {"bidderName": "ColorPro", "baseAmount": 87500, "state": "posted"},
       route="/trades/{id}/bids", save={"bid2": lambda j: j["trade"]["bids"][-1]["bidId"]})
d.call("POST", f"/trades/{tid}/bids", {"bidderName": "Late Co", "state": "bidding"},
       route="/trades/{id}/bids", save={"bid3": lambda j: j["trade"]["bids"][-1]["bidId"]})
bid1, bid2, bid3 = d.a.vars.get("bid1"), d.a.vars.get("bid2"), d.a.vars.get("bid3")
d.call("PATCH", f"/bids/{bid1}", {"baseAmount": 89900}, route="/bids/{id}")
d.call("PATCH", f"/bids/{bid1}", {"state": "nonsense"}, route="/bids/{id}")
d.call("PUT", f"/trades/{tid}/pick", {"bidId": bid2}, route="/trades/{id}/pick")
d.call("PUT", f"/trades/{tid}/buyout", {"buyoutPct": 4}, route="/trades/{id}/buyout")
d.call("PUT", f"/trades/{tid}/buyout", {"anticipatedValue": 84000}, route="/trades/{id}/buyout")
d.call("PUT", f"/trades/{tid}/buyout", {}, route="/trades/{id}/buyout")
d.call("PATCH", f"/bids/{bid2}", {"buyoutSavings": 1500}, route="/bids/{id}")
d.call("PATCH", f"/trades/{tid}", {"plugAmount": 95000}, route="/trades/{id}")
d.call("PATCH", f"/trades/{tid}", {"clearPlug": True, "adjustment": 1200}, route="/trades/{id}")
d.call("PUT", f"/trades/{tid}/lanes", {"order": [bid2, bid1, bid3], "hidden": [bid3]}, route="/trades/{id}/lanes")
d.call("PUT", f"/trades/{tid}/zones", {"shares": {"A": 0.6, "B": 0.4}}, route="/trades/{id}/zones")
d.call("PUT", f"/trades/{tid}/zones", {"shares": {"A": 0.6}}, route="/trades/{id}/zones")
d.call("DELETE", f"/bids/{bid3}", route="/bids/{id}")
d.call("GET", "/projects/1/budgets")
d.call("POST", f"/projects/{pid}/budgets", {"budgetName": "Owner budget", "values": [{"csiCode": "09 91 00", "amount": 80000}]},
       route="/projects/{id}/budgets")
d.call("POST", f"/versions/{vid2}/budgets/copy", {"fromVersionId": pvid}, route="/versions/{id}/budgets/copy")
d.call("GET", f"/versions/{pvid}/bid-board", route="/versions/{id}/bid-board")

# ------------------------------------------------------------------ scope match
section("scope match")
d.call("GET", "/trades/21/scope", save={"line21": lambda j: [l for l in j["lines"] if not l.get("isHeading")][0]["lineId"],
                                        "bid21": lambda j: j["trade"]["bids"][0]["bidId"] if "trade" in j else j["bids"][0]["bidId"]})
d.call("GET", f"/trades/{tid}/scope", route="/trades/{id}/scope")
d.call("POST", f"/trades/{tid}/lines", {"lineText": "Prime and paint gypsum board", "desired": "included", "count": 1},
       route="/trades/{id}/lines", save={"ln": lambda j: find(j, "lineId")})
d.call("POST", f"/trades/{tid}/lines", {"isHeading": True, "lineText": "Exterior"}, route="/trades/{id}/lines")
ln = d.a.vars.get("ln")
d.call("PATCH", f"/lines/{ln}", {"lineText": "Prime + 2 coats on gypsum board", "lineNote": "Level 4"}, route="/lines/{id}")
d.call("PUT", "/answers", {"items": [{"lineId": ln, "bidId": bid1, "value": "Included"},
                                     {"lineId": ln, "bidId": bid2, "value": "2,500"}]})
d.call("PUT", "/answers", {"items": [{"lineId": ln, "bidId": bid2, "value": "=1200+300", "note": "per plans"}]})
d.call("PUT", "/answers", {"items": [{"lineId": ln, "bidId": bid2, "cellColour": "amber"}]})
d.call("PUT", "/answers", {"items": []})
d.call("GET", "/admin/templates", save={"kit": lambda j: (j.get("scopeKits") or j.get("kits") or j["scope-kit"])[0]["id"]
                                        if isinstance(j, dict) else j[0]["id"]})
d.call("GET", f"/trades/{tid}/estimate", route="/trades/{id}/estimate")
d.call("PUT", f"/trades/{tid}/estimate", [{"lineText": "Walls", "qty": 12000, "uomCode": "SF", "unitCost": 2.1},
                                          {"lineText": "Doors", "qty": 40, "uomCode": "EA", "unitCost": 95}],
       route="/trades/{id}/estimate")
d.call("GET", f"/trades/{tid}/scratch", route="/trades/{id}/scratch")
d.call("PUT", f"/trades/{tid}/scratch", {"sheet": {"A1": "hello", "B2": 42}}, route="/trades/{id}/scratch")
d.call("GET", f"/trades/{tid}/scratch", route="/trades/{id}/scratch")

# ------------------------------------------------------------------ scope extras
section("scope match extras: documents, qualifications, requirements")
d.call("GET", f"/trades/{tid}/documents", route="/trades/{id}/documents")
d.call("POST", f"/trades/{tid}/documents", files={"file": ("spec.pdf", tiny_pdf(), "application/pdf")}, data={"bidId": str(bid1)},
       route="/trades/{id}/documents", save={"tdoc": lambda j: j["added"][0]})
tdoc = d.a.vars.get("tdoc")
d.call("PATCH", f"/documents/{tdoc}/export", {"forExport": True}, route="/documents/{id}/export")
d.call("PUT", f"/trades/{tid}/documents/order", {"ids": [tdoc]}, route="/trades/{id}/documents/order")
d.call("GET", "/qualification-sets", save={"qset": lambda j: j[0]["setId"] if j and "setId" in j[0] else j[0]["qualificationSetId"]})
d.call("GET", f"/trades/{tid}/qualifications", route="/trades/{id}/qualifications")
d.call("POST", f"/trades/{tid}/qualifications", {"kind": "exclusion", "qualText": "Excludes lead abatement", "showToClient": True},
       route="/trades/{id}/qualifications", save={"q1": lambda j: j["trade"][-1]["qualificationId"]})
q1 = d.a.vars.get("q1")
d.call("PATCH", f"/qualifications/{q1}?tradeId={tid}", {"qualText": "Excludes lead and asbestos abatement"}, route="/qualifications/{id}")
d.call("POST", f"/trades/{tid}/qualifications/apply-set", {"setId": d.a.vars.get("qset", 1)}, route="/trades/{id}/qualifications/apply-set")
d.call("DELETE", f"/qualifications/{q1}?tradeId={tid}", route="/qualifications/{id}")
d.call("GET", f"/versions/{pvid}/requirements", route="/versions/{id}/requirements")
d.call("POST", f"/versions/{pvid}/requirements/lines", {"sectionName": "General", "lineText": "Temporary toilets", "desired": "included"},
       route="/versions/{id}/requirements/lines", save={"rl": lambda j: find(j, "requirementLineId")})
rl = d.a.vars.get("rl")
d.call("PATCH", f"/requirements/lines/{rl}?versionId={pvid}", {"lineText": "Temporary toilets (2)"}, route="/requirements/lines/{rid}")
d.call("POST", f"/versions/{pvid}/requirements/apply-template", {"setId": 1}, route="/versions/{id}/requirements/apply-template")
d.call("DELETE", f"/requirements/lines/{rl}?versionId={pvid}", route="/requirements/lines/{rid}")

# ------------------------------------------------------------------ kits
d.call("POST", f"/trades/{tid2}/apply-kit", {"kitId": d.a.vars.get("kit", 1)}, route="/trades/{id}/apply-kit")
d.call("DELETE", f"/lines/{ln}", route="/lines/{id}")

# ------------------------------------------------------------------ roll-up
section("price roll-up")
d.call("GET", "/versions/2/price-roll-up")
d.call("GET", f"/versions/{pvid}/price-roll-up", route="/versions/{id}/price-roll-up")
d.call("GET", "/versions/2/fee-carve-outs")
d.call("PUT", f"/versions/{pvid}/fee-carve-outs", {"applyFeeExcludes": True, "feeExcludes": ["bond"], "feePct": 3.0},
       route="/versions/{id}/fee-carve-outs")
d.call("POST", f"/versions/{pvid}/indirect", {"itemName": "Builder's risk", "amount": 12500, "outsideFee": False},
       route="/versions/{id}/indirect", save={"ind": lambda j: [v for k, v in j["indirect"][-1].items() if k.lower().endswith("id")][0]})
ind = d.a.vars.get("ind")
d.call("PATCH", f"/indirect/{ind}", {"amount": 13250}, route="/indirect/{id}")
d.call("DELETE", f"/indirect/{ind}", route="/indirect/{id}")

# ------------------------------------------------------------------ alternates, allowances, unit prices
section("alternates, allowances, unit prices")
d.call("GET", "/versions/2/alternates")
d.call("POST", f"/versions/{pvid}/alternates", {"kind": "alternate", "description": "Upgrade to epoxy floor paint", "status": "pending"},
       route="/versions/{id}/alternates", save={"alt": lambda j: j["items"][-1]["optionId"]})
alt = d.a.vars.get("alt")
d.call("PATCH", f"/alternates/{alt}", {"description": "Epoxy floor coating", "included": True}, route="/alternates/{id}")
d.call("GET", f"/trades/{tid}/alternates", route="/trades/{id}/alternates")
d.call("PUT", f"/trades/{tid}/alternates", [{"optionId": alt, "amount": 6400, "note": "ColorPro"}], route="/trades/{id}/alternates")
d.call("POST", f"/versions/{pvid}/alternates/bulk", {"ids": [alt], "status": "accepted"}, route="/versions/{id}/alternates/bulk")
d.call("GET", "/versions/2/allowances")
d.call("POST", f"/versions/{pvid}/allowances", {"kind": "Owner prescribed", "description": "Signage allowance"},
       route="/versions/{id}/allowances", save={"alw": lambda j: find(j, "sumId")})
alw = d.a.vars.get("alw")
d.call("PATCH", f"/allowances/{alw}", {"description": "Interior signage allowance", "tradeId": tid}, route="/allowances/{id}")
d.call("POST", f"/versions/{pvid}/allowances/status", {"items": [{"sumId": alw, "tradeId": tid}], "included": True},
       route="/versions/{id}/allowances/status")
d.call("POST", f"/allowances/{alw}/apply", {"tradeId": tid, "amount": 5000}, route="/allowances/{id}/apply")
d.call("POST", f"/versions/{pvid}/allowances/delete", {"ids": [alw]}, route="/versions/{id}/allowances/delete")
d.call("GET", "/versions/2/unit-prices")
d.call("POST", f"/versions/{pvid}/unit-prices", {"description": "Extra coat per SF", "unit": "SF"},
       route="/versions/{id}/unit-prices", save={"up": lambda j: j["items"][-1]["unitRateId"]})
up = d.a.vars.get("up")
d.call("PATCH", f"/unit-prices/{up}", {"comments": "per added coat"}, route="/unit-prices/{id}")
d.call("GET", f"/trades/{tid}/unit-prices", route="/trades/{id}/unit-prices")
d.call("PUT", f"/trades/{tid}/unit-prices", [{"unitRateId": up, "price": 0.85}], route="/trades/{id}/unit-prices")
d.call("POST", f"/versions/{pvid}/unit-prices/delete", {"ids": [up]}, route="/versions/{id}/unit-prices/delete")

# ------------------------------------------------------------------ crew, precon, costs
section("crew plan, precon services, project overheads")
d.call("GET", "/projects/1/crew", save={"crew1": lambda j: j["members"][0]["teamMemberId"],
                                        "week1": lambda j: j["weeks"][0]["weekId"] if j.get("weeks") else None})
d.call("PUT", f"/projects/{pid}/schedule", {"startsOn": "2027-01-04", "preconWeeks": 8, "buildWeeks": 40, "closeoutWeeks": 4},
       route="/projects/{id}/schedule")
d.call("PUT", f"/projects/{pid}/dates", {"buildStartOn": "2027-03-01", "buildEndOn": "2027-12-17", "preview": True}, route="/projects/{id}/dates")
d.call("PUT", f"/projects/{pid}/dates", {"buildStartOn": "2027-03-01", "buildEndOn": "2027-12-17"}, route="/projects/{id}/dates")
d.call("PATCH", f"/projects/{pid}/crew-settings", {"salaryEscalationPct": 3.5}, route="/projects/{id}/crew-settings")
d.call("POST", f"/projects/{pid}/crew", {"staffRoleId": 1, "roleLabel": "Project manager", "teamGroup": "operations", "hourlyCost": 72},
       route="/projects/{id}/crew", save={"cm": lambda j: find(j, "teamMemberId")})
d.call("GET", f"/projects/{pid}/crew", route="/projects/{id}/crew",
       save={"pweek": lambda j: [w for w in j["weeks"] if w["phase"] == "build"][3]["weekId"],
             "pmonth": lambda j: [w for w in j["weeks"] if w["phase"] == "build"][5]["monthNo"]})
cm = d.a.vars.get("cm")
d.call("PATCH", f"/crew/{cm}", {"quotedPct": 80, "note": "full time in build"}, route="/crew/{id}")
d.call("PUT", f"/crew/{cm}/hours", {"cells": [{"weekId": d.a.vars.get("pweek", 0), "hours": 40}]}, route="/crew/{id}/hours")
d.call("PUT", f"/crew/{cm}/month-hours", {"monthNo": "{pmonth}", "hours": 160}, route="/crew/{id}/month-hours")
d.call("PUT", f"/crew/{cm}/phase-hours", [{"phase": "build", "hours": 30}], route="/crew/{id}/phase-hours")
d.call("PUT", f"/crew/{cm}/per-diem", {"placeId": 1, "kind": "both", "days": "weekdays", "start": "2027-03-01", "end": "2027-03-26"}, route="/crew/{id}/per-diem")
d.call("POST", f"/projects/{pid}/crew/reset-rates", route="/projects/{id}/crew/reset-rates")
d.call("PUT", "/columns/crew", {"columns": ["role", "staff", "rate"], "projectId": pid}, route="/columns/{grid}")
d.call("DELETE", f"/crew/{cm}", route="/crew/{id}")
d.call("GET", "/versions/2/precon-team")
d.call("POST", f"/versions/{pvid}/precon-team", {"teamGroup": "operations", "staffRoleId": 1, "postingRate": 95},
       route="/versions/{id}/precon-team", save={"pm": lambda j: find(j, "preconMemberId")})
pm = d.a.vars.get("pm")
d.call("PATCH", f"/precon-team/{pm}", {"postingRate": 99}, route="/precon-team/{id}")
d.call("GET", "/versions/2/precon-tasks", save={"act": lambda j: j["activities"][0]["activityId"] if isinstance(j, dict) and j.get("activities") else 1})
d.call("PUT", f"/versions/{pvid}/precon-tasks", {"activityIds": [d.a.vars.get("act", 1)], "adhoc": ["Site walk"]}, route="/versions/{id}/precon-tasks")
d.call("PUT", f"/precon-team/{pm}/tasks", [{"activityId": d.a.vars.get("act", 1), "hours": 12}], route="/precon-team/{id}/tasks")
d.call("POST", f"/versions/{pvid}/precon-team", {"teamGroup": "operations", "staffRoleId": 1},
       route="/versions/{id}/precon-team", save={"pm2": lambda j: find(j, "preconMemberId")})
d.call("DELETE", f"/precon-team/{d.a.vars.get('pm2')}", route="/precon-team/{id}")
d.call("POST", f"/versions/{pvid}/precon-team/delete", {"ids": [pm]}, route="/versions/{id}/precon-team/delete")
d.call("GET", "/versions/2/costs?area=genreq", route="/versions/{id}/costs")
d.call("GET", "/versions/2/costs?area=precon", route="/versions/{id}/costs")
d.call("GET", "/versions/2/costs", route="/versions/{id}/costs")
d.call("POST", f"/versions/{pvid}/costs", {"area": "genreq", "categoryName": "Site", "itemName": "Dumpsters", "qty": 10, "uomCode": "EA", "rate": 650},
       route="/versions/{id}/costs", save={"cost": lambda j: find(j, "costLineId")})
cost = d.a.vars.get("cost")
d.call("PATCH", f"/costs/{cost}", {"qty": 12}, route="/costs/{id}")
d.call("PUT", f"/versions/{pvid}/costs/quoted", {"area": "genreq", "quotedPct": 100}, route="/versions/{id}/costs/quoted")
d.call("POST", f"/versions/{pvid}/costs/apply-kit", {"costKitId": 1}, route="/versions/{id}/costs/apply-kit")
d.call("DELETE", f"/costs/{cost}", route="/costs/{id}")
d.call("POST", f"/versions/{pvid}/costs", {"area": "genreq", "categoryName": "Site", "itemName": "Fencing", "qty": 1, "rate": 4000},
       route="/versions/{id}/costs", save={"cost2": lambda j: find(j, "costLineId")})
d.call("POST", f"/versions/{pvid}/costs/delete?area=genreq", {"ids": [d.a.vars.get("cost2")]}, route="/versions/{id}/costs/delete")

# ------------------------------------------------------------------ documents and proposal reader
section("documents and bid inbox")
d.call("GET", "/projects/1/documents")
d.call("POST", f"/projects/{pid}/documents", files={"file": ("drawings.pdf", tiny_pdf(), "application/pdf")}, data={"kind": "drawing"},
       route="/projects/{id}/documents", save={"pdoc": lambda j: j["added"][0]})
pdoc = d.a.vars.get("pdoc")
d.call("GET", f"/documents/{pdoc}/file", route="/documents/{id}/file", binary=True)
d.call("POST", f"/bids/{bid1}/proposals", files={"file": ("quote.pdf", quote_pdf(), "application/pdf")}, route="/bids/{id}/proposals",
       save={"rid": lambda j: j["readingId"]})
time.sleep(4)   # the proposal reader works in the background
rid = d.a.vars.get("rid")
d.call("GET", f"/readings/{rid}", route="/readings/{id}")
d.call("POST", f"/readings/{rid}/decide", {"all": "reject"}, route="/readings/{id}/decide")
d.call("DELETE", f"/documents/{pdoc}", route="/documents/{id}")

# ------------------------------------------------------------------ bid portal
section("bid portal")
d.call("GET", f"/trades/{tid}/invites", route="/trades/{id}/invites")
d.call("POST", f"/trades/{tid}/invites", {"bidId": bid1, "email": "estimator@brushworks.example", "message": "Please price", "expiresDays": 7},
       route="/trades/{id}/invites", save={"inv": lambda j: find(j, "inviteId"),
                                           "ptok": lambda j: j["link"].rsplit("/", 1)[-1]})
inv = d.a.vars.get("inv")
d.call("POST", f"/invites/{inv}/resend", route="/invites/{id}/resend", save={"ptok": lambda j: j["link"].rsplit("/", 1)[-1]})
d.call("GET", "/portal/{ptok}", route="/portal/{token}", auth=False)
d.call("GET", "/portal/not-a-real-token", route="/portal/{token}", auth=False)
d.call("POST", "/portal/{ptok}", {"baseAmount": 90500, "notes": "Includes primer", "answers": []}, route="/portal/{token}", auth=False,
       save={"sub": lambda j: j.get("submissionId")})
d.call("GET", f"/trades/{tid}/invites", route="/trades/{id}/invites", save={"sub2": lambda j: next((x.get("submissionId") for x in j if x.get("submissionId")), None)})
sub = d.a.vars.get("sub") or d.a.vars.get("sub2") or 0
d.call("GET", f"/submissions/{sub}", route="/submissions/{id}")
d.call("POST", f"/submissions/{sub}/decide", {"decision": "accepted"}, route="/submissions/{id}/decide")
d.call("DELETE", f"/invites/{inv}", route="/invites/{id}")

# ------------------------------------------------------------------ excel import
section("excel import")
d.call("GET", "/template.xlsx", binary=True)
tpl = (FIX / "import-sample.xlsx").read_bytes()
d.call("POST", "/imports/check", files={"file": ("import.xlsx", tpl, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")},
       save={"itok": lambda j: j["token"]})
d.call("POST", "/imports/check", files={"file": ("import.txt", b"hello", "text/plain")})
d.call("GET", "/imports/{itok}", route="/imports/{token}")
d.call("POST", "/imports/{itok}/create", route="/imports/{token}/create")
d.call("POST", f"/versions/{pvid}/imports/check", files={"file": ("import.xlsx", tpl, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")},
       route="/versions/{id}/imports/check")

# ------------------------------------------------------------------ exports
section("exports")
for kind, q in [("portfolio.xlsx", ""), ("bid-board.xlsx", "?versionId=2"), ("price-roll-up.xlsx", "?versionId=2"),
                ("price-roll-up.pdf", "?versionId=2"), ("crew-plan.xlsx", "?versionId=2"), ("precon-services.xlsx", "?versionId=2"),
                ("project-overheads.xlsx", "?versionId=2"), ("scope-match.xlsx", "?tradeId=21"), ("trade-scope-sheet.xlsx", "?tradeId=21"),
                ("trade-bids.xlsx", "?tradeId=21"), ("trade-package.pdf", "?tradeId=21"), ("bid-quotes.pdf", "?tradeId=21"),
                ("nope.xlsx", "")]:
    d.call("GET", f"/exports/{kind}{q}", route="/exports/{kind}", binary=True)

# ------------------------------------------------------------------ AI proxy (AI service may be down: both must answer the same)
section("AI chat proxy")
d.call("GET", "/ai/projects/1/summary")
d.call("GET", "/ai/trades/21/summary")
d.call("GET", "/ai/sessions")
d.call("GET", "/ai/sessions/00000000-0000-0000-0000-000000000001", route="/ai/sessions/{id}")
d.call("POST", "/ai/feedback", {"messageId": "00000000-0000-0000-0000-000000000001", "rating": 1})
d.call("POST", "/ai/chat", {"message": "What is the lowest bid on concrete?", "context": {"projectId": 1, "versionId": 2}})
d.call("GET", "/ai/sessions", save={"sid": lambda j: j["sessions"][0]["sessionId"]})
d.call("GET", "/ai/sessions/{sid}", route="/ai/sessions/{id}", save={"mid": lambda j: [m for m in j["messages"] if m.get("role") == "assistant"][-1]["messageId"]})
d.call("POST", "/ai/feedback", {"messageId": "{mid}", "sessionId": "{sid}", "rating": 1, "comment": "useful"})
d.call("PATCH", "/ai/sessions/{sid}", {"title": "Concrete question", "pinned": True}, route="/ai/sessions/{id}")
d.call("DELETE", "/ai/sessions/{sid}", route="/ai/sessions/{id}")

# ------------------------------------------------------------------ template library and admin
section("template library and company admin")
d.call("GET", "/admin/template-library")
for kind in ("trade-scope", "general-scope", "clarifications", "expenses"):
    d.call("POST", f"/admin/template-library/{kind}", {"name": f"Compare {kind}", "description": "made by the compare suite",
                                                       "csiCode": "03 31 00" if kind == "trade-scope" else None,
                                                       "area": "genreq" if kind == "expenses" else None,
                                                       "lines": [{"section": "General", "text": "First line"}, {"text": "Second line"}]},
           route="/admin/template-library/{kind}", save={f"lib_{kind}": lambda j: j["template"]["id"]})
    lid = d.a.vars.get(f"lib_{kind}")
    d.call("GET", f"/admin/template-library/{kind}/{lid}", route="/admin/template-library/{kind}/{id}")
    d.call("PUT", f"/admin/template-library/{kind}/{lid}", {"name": f"Compare {kind} v2", "lines": [{"text": "Only line"}]},
           route="/admin/template-library/{kind}/{id}")
    d.call("DELETE", f"/admin/template-library/{kind}/{lid}", route="/admin/template-library/{kind}/{id}")
d.call("GET", "/admin/template-library/nope/1", route="/admin/template-library/{kind}/{id}")
d.call("GET", "/admin/company")
d.call("PATCH", "/admin/company", {"helpEmail": "help@northshore.example", "brandAccent": "#d8ef58"})
d.call("GET", "/admin/users")
d.call("POST", "/admin/users/invite", {"email": "new.estimator@northshore.example", "givenName": "Nia", "familyName": "Stone", "role": "estimator"},
       save={"uinv": lambda j: j.get("inviteId") or j["invite"]["inviteId"],
             "utok": lambda j: (j.get("link") or j["invite"]["link"]).rsplit("/", 1)[-1]})
d.call("GET", "/auth/invite/{utok}", route="/auth/invite/{token}", auth=False)
d.call("POST", "/auth/invite/accept", {"token": "{utok}", "password": "short"}, auth=False)
d.call("POST", "/auth/invite/accept", {"token": "{utok}", "password": "Correct-Horse-9", "givenName": "Nia", "familyName": "Stone"}, auth=False,
       ignore={"colour"})   # new people get a random colour
d.call("POST", "/admin/users/invite", {"email": "second.estimator@northshore.example", "givenName": "Ola", "familyName": "Berg", "role": "estimator"},
       save={"uinv2": lambda j: find(j, "inviteId")})
d.call("DELETE", f"/admin/users/invite/{d.a.vars.get('uinv2')}", route="/admin/users/invite/{id}")
d.call("PATCH", "/admin/users/6", {"jobTitle": "Senior estimator"}, route="/admin/users/{id}")
d.call("GET", "/admin/partners")
# without diverseTags both APIs fail with 500 (text[] column gets a null text): same bug in both
d.call("POST", "/admin/partners", {"companyName": "Compare Coatings Inc"})
d.call("POST", "/admin/partners", {"companyName": "Compare Coatings Inc", "contactName": "Pat Lee", "contactEmail": "pat@cc.example",
                                   "diverseTags": [], "csiCodes": ["09 91 00"]}, save={"partner": lambda j: j.get("partnerId") or j["partner"]["partnerId"]})
prt = d.a.vars.get("partner")
d.call("PATCH", f"/admin/partners/{prt}", {"isPrequalified": True, "prequalExpires": "2027-06-30"}, route="/admin/partners/{id}")
d.call("DELETE", f"/admin/partners/{prt}", route="/admin/partners/{id}")
d.call("GET", "/admin/staff")
d.call("POST", "/admin/staff", {"fullName": "Dev Kumar", "staffRoleId": 1, "hourlyCost": 61, "billRate": 120},
       save={"staff": lambda j: j.get("staffId") or j["staff"]["staffId"]})
d.call("PATCH", f"/admin/staff/{d.a.vars.get('staff')}", {"billRate": 125}, route="/admin/staff/{id}")
d.call("POST", "/admin/staff-roles", {"roleName": "Compare role", "shortName": "CR", "seniority": 3, "defaultRate": 88},
       save={"role": lambda j: j.get("staffRoleId") or j["role"]["staffRoleId"]})
d.call("PATCH", f"/admin/staff-roles/{d.a.vars.get('role')}", {"defaultRate": 90}, route="/admin/staff-roles/{id}")
d.call("DELETE", f"/admin/staff-roles/{d.a.vars.get('role')}", route="/admin/staff-roles/{id}")
d.call("GET", "/admin/templates")
d.call("GET", "/admin/templates/scope-kit/1/lines", route="/admin/templates/{kind}/{id}/lines")
d.call("GET", "/admin/templates/requirement-set/1/lines", route="/admin/templates/{kind}/{id}/lines")
d.call("GET", "/admin/templates/bad/1/lines", route="/admin/templates/{kind}/{id}/lines")
d.call("PATCH", "/admin/templates/scope-kit/1", {"isActive": True}, route="/admin/templates/{kind}/{id}")
d.call("GET", "/admin/export.json")
d.call("GET", "/admin/audit")
d.call("GET", "/admin/audit?verb=trade.create", route="/admin/audit")

# ------------------------------------------------------------------ accounts (sign-up, passwords)
section("accounts")
stamp = "cmp" + str(int(time.time()))
d.call("POST", "/auth/signup", {"companyName": "Acme", "givenName": "A", "familyName": "B", "email": f"weak.{stamp}@x.example", "password": "short"}, auth=False)
d.call("POST", "/auth/signup", {"companyName": f"Acme {stamp}", "givenName": "Ada", "familyName": "Lovelace", "email": f"ada.{stamp}@acme.example", "password": "Correct-Horse-9"}, auth=False,
       ignore={"colour"})
d.call("POST", "/auth/forgot", {"email": EMAIL}, auth=False)
d.call("POST", "/auth/forgot", {"email": "nobody@nowhere.example"}, auth=False)
d.call("POST", "/auth/reset", {"token": "bad-token", "password": "Correct-Horse-9"}, auth=False)
d.call("POST", "/auth/change-password", {"currentPassword": "wrong", "newPassword": "Correct-Horse-9"})
d.call("POST", "/auth/change-password", {"currentPassword": PASSWORD, "newPassword": "Correct-Horse-9"})
d.call("POST", "/auth/change-password", {"currentPassword": "Correct-Horse-9", "newPassword": PASSWORD + "-again"})
d.call("POST", "/auth/sessions/revoke-others")

# ------------------------------------------------------------------ deletes last
section("clean-up deletes")
d.call("DELETE", f"/trades/{tid2}", route="/trades/{id}")
d.call("DELETE", f"/projects/{pid}", route="/projects/{id}")
d.call("POST", "/auth/logout")
d.call("GET", "/me")   # sign-ins are cached for 30 s, so this still answers 200 on both

sys.exit(d.summary(str(Path(__file__).with_name("routes.tsv"))))
