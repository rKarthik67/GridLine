"""
One place to open the asyncpg pool for the ai service, the worker and the eval runner.

search_path: the `vector` type comes from the pgvector extension, which lives in whichever
schema it was created in -- `public` on new installs, but `preconicai` on databases where
migration 017 ran with the API's search path (preconicai, public). The preconic_ai role's
default search path ("$user", public) doesn't include preconicai, so `::vector` casts failed
with 'type "vector" does not exist'. Listing both schemas makes either install work; every
table is still schema-qualified in the SQL (ai.*, preconicai.*).
"""
from __future__ import annotations

import asyncpg

SEARCH_PATH = "ai, public, preconicai"


async def create_pool(database_url: str, min_size: int = 1, max_size: int = 10) -> asyncpg.Pool:
    return await asyncpg.create_pool(
        database_url, min_size=min_size, max_size=max_size,
        server_settings={"search_path": SEARCH_PATH, "application_name": "preconic-ai"},
    )
