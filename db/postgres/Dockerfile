# Same postgres:17-alpine image, same data layout, same text sorting (musl) — only addition is the
# pgvector extension compiled in. Do NOT switch to the Debian-based pgvector/pgvector:pg17 image on this
# same data volume: Alpine (musl) and Debian (glibc) sort text differently, which can silently corrupt
# text indexes. See docs/08-preconic-ai-rag-plan.md §17.3.
FROM postgres:17-alpine
RUN apk add --no-cache --virtual .build git build-base clang llvm \
 && git clone --depth 1 --branch v0.8.0 https://github.com/pgvector/pgvector.git /tmp/pgvector \
 && cd /tmp/pgvector && make OPTFLAGS="" && make install \
 && rm -rf /tmp/pgvector && apk del .build
