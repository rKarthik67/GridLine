"""
fastembed (ONNX, CPU) wrapper around BAAI/bge-base-en-v1.5 (768-dim), replacing the
demo's sentence-transformers + ChromaDB embedding function.

Lazily loads the model once (module-level singleton, same pattern as the demo's
`get_embedding_function()`), so importing this module doesn't pay the ONNX model
download/load cost unless embeddings are actually requested.
"""
from __future__ import annotations

import hashlib
import re

MAX_CHUNK_CHARS = 1800
OVERLAP_CHARS = 200

_singleton: "Embedder | None" = None


class Embedder:
    def __init__(self, model_name: str = "BAAI/bge-base-en-v1.5", cache_dir: str = "/models"):
        from fastembed import TextEmbedding

        self.model_name = model_name
        self._model = TextEmbedding(model_name=model_name, cache_dir=cache_dir)

    def embed_one(self, text: str) -> list[float]:
        return self.embed_many([text])[0]

    def embed_many(self, texts: list[str]) -> list[list[float]]:
        if not texts:
            return []
        return [vec.tolist() for vec in self._model.embed(texts)]


def get_embedder(model_name: str | None = None, cache_dir: str | None = None) -> Embedder:
    global _singleton
    if _singleton is None:
        from app.settings import get_settings

        settings = get_settings()
        _singleton = Embedder(
            model_name=model_name or settings.embed_model,
            cache_dir=cache_dir or settings.embed_cache_dir,
        )
    return _singleton


def content_hash(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def chunk_text(text: str, max_chars: int = MAX_CHUNK_CHARS, overlap: int = OVERLAP_CHARS) -> list[str]:
    """Overlapping-window splitter. Tries paragraph/heading boundaries first, falls
    back to raw character windows for any paragraph that's still too long.
    """
    text = text.strip()
    if not text:
        return []
    if len(text) <= max_chars:
        return [text]

    # First pass: split on blank lines / markdown headings into paragraphs.
    paragraphs = re.split(r"\n\s*\n|(?=^#{1,6}\s)", text, flags=re.MULTILINE)
    paragraphs = [p.strip() for p in paragraphs if p.strip()]
    if not paragraphs:
        paragraphs = [text]

    chunks: list[str] = []
    current = ""
    for para in paragraphs:
        candidate = (current + "\n\n" + para).strip() if current else para
        if len(candidate) <= max_chars:
            current = candidate
            continue

        if current:
            chunks.append(current)
        if len(para) <= max_chars:
            current = para
        else:
            # paragraph itself too long -- raw character windows with overlap
            start = 0
            while start < len(para):
                end = start + max_chars
                chunks.append(para[start:end])
                if end >= len(para):
                    start = end
                else:
                    start = end - overlap
            current = ""

    if current:
        chunks.append(current)

    # Apply overlap between adjacent paragraph-based chunks so context isn't lost at
    # boundaries (skip overlap for chunks produced by the raw-window fallback above,
    # which already carries its own overlap).
    overlapped: list[str] = []
    for i, c in enumerate(chunks):
        if i == 0 or len(c) >= max_chars:
            overlapped.append(c)
            continue
        prev = chunks[i - 1]
        tail = prev[-overlap:] if len(prev) > overlap else prev
        overlapped.append((tail + "\n\n" + c) if tail else c)

    return overlapped
