"""
ai-worker entrypoint: `python -m worker.run`.

- Ingests the product corpus once at startup.
- On the very first loop iteration, does a full company backfill (no cursor).
- Every iteration after that, polls the `ActivityEvent` change feed.
- Every 60th iteration (~1 hour), also re-runs the full backfill as a cheap substitute
  for a real nightly-reconcile scheduler (plan §8.3's "nightly: full reconcile" --
  phase 1 doesn't need more than this).
"""
from __future__ import annotations

import asyncio
import logging
import os

logger = logging.getLogger("worker.run")

POLL_INTERVAL_SECONDS = 60
FULL_RESCAN_EVERY_N_ITERATIONS = 60


async def main() -> None:
    import asyncpg

    from app.settings import get_settings
    from worker import ingest_company, ingest_product

    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(name)s %(levelname)s %(message)s")

    settings = get_settings()
    storage_root = os.environ.get("STORAGE_ROOT", "/data")

    from app.db import create_pool
    pool = await create_pool(settings.database_url, min_size=1, max_size=5)
    try:
        logger.info("starting product ingest")
        await ingest_product.run(pool=pool)

        iteration = 0
        while True:
            try:
                if iteration == 0:
                    logger.info("starting company backfill")
                    await ingest_company.backfill(pool=pool, storage_root=storage_root)
                else:
                    await ingest_company.poll_activity(pool=pool, storage_root=storage_root)

                if iteration > 0 and iteration % FULL_RESCAN_EVERY_N_ITERATIONS == 0:
                    logger.info("periodic full company rescan")
                    await ingest_company.backfill(pool=pool, storage_root=storage_root)
            except Exception:  # noqa: BLE001
                logger.exception("ingestion iteration failed, will retry next cycle")

            iteration += 1
            await asyncio.sleep(POLL_INTERVAL_SECONDS)
    finally:
        await pool.close()


if __name__ == "__main__":
    asyncio.run(main())
