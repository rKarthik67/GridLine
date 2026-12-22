# Comparing the first API with API 2.0

## One command (Windows)

From the `PreconicAI` folder, with PostgreSQL running:

```
ai\.venv\Scripts\python api-2.0\tests\compare\compare.py
```

It asks for the postgres password and a PreconicAI sign-in (an administrator of the company that owns project
EST-24031, e.g. the demo admin), then:

1. copies your `preconicai` database twice (`pc_compare_a`, `pc_compare_b`) — your real database is only read;
2. builds both APIs and starts the first API on :5090 and 2.0 on :5091, each on its own copy, with AI turned off;
3. runs `suite.py`: 275+ calls covering all 184 routes, sent to both in the same order; status, content type and
   JSON must match (timestamps, tokens, trace ids masked); Excel exports are compared cell by cell;
4. runs `dbdiff.py`: every row both APIs wrote to their copies must be the same;
5. stops both and drops the two copies (`--keep` keeps them).

Options: `--pg-bin "C:\Program Files\PostgreSQL\17\bin"` if psql is not on PATH, `--source-db`, `--db-user`,
`--no-build`. Set `PGPASSWORD`, `COMPARE_EMAIL`, `COMPARE_PASSWORD` to skip the questions.
The full log is printed at the end; Excel files that differ are saved in `%TEMP%\preconic-compare-files`.

## The pieces

| File | What |
|---|---|
| `compare.py` | runs everything above |
| `suite.py` | the calls (run it yourself against any two running APIs: `python suite.py http://localhost:5080 http://localhost:5081`) |
| `dual.py` | sends each call to both and compares |
| `dbdiff.py` | compares two databases after the suite |
| `ui_check.mjs` | opens every page of the web app against one API (Playwright) and records failed calls and page text; run it for each API, then `--compare` |
| `timing.py` | the same read calls many times against both, median times |
| `routes.tsv` | every route of the first API (used for the coverage count) |
| `fixtures/` | the workbook and PDF the suite uploads |
