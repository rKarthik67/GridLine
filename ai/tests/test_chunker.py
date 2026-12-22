from app.embedding import MAX_CHUNK_CHARS, OVERLAP_CHARS, chunk_text


def test_short_text_is_single_chunk():
    text = "This is a short paragraph."
    chunks = chunk_text(text)
    assert chunks == [text]


def test_empty_text_is_no_chunks():
    assert chunk_text("") == []
    assert chunk_text("   \n\n  ") == []


def test_long_text_splits_into_multiple_chunks():
    paragraph = "word " * 100  # ~500 chars
    text = "\n\n".join([paragraph] * 10)  # ~5000 chars, well over MAX_CHUNK_CHARS
    chunks = chunk_text(text, max_chars=1800, overlap=200)
    assert len(chunks) > 1
    for c in chunks:
        # allow a little slack for the prepended overlap tail
        assert len(c) <= 1800 + 200 + 10


def test_raw_window_fallback_for_one_giant_paragraph():
    # a single paragraph (no blank-line breaks) longer than max_chars must still split
    text = "x" * 5000
    chunks = chunk_text(text, max_chars=1800, overlap=200)
    assert len(chunks) >= 3
    assert all(len(c) <= 1800 for c in chunks)
    # reconstructing without overlap should recover the original length order of magnitude
    assert sum(len(c) for c in chunks) >= len(text)


def test_overlap_present_between_adjacent_chunks():
    paragraph_a = "Alpha section. " * 100
    paragraph_b = "Beta section. " * 100
    text = paragraph_a.strip() + "\n\n" + paragraph_b.strip()
    chunks = chunk_text(text, max_chars=len(paragraph_a) - 50, overlap=OVERLAP_CHARS)
    assert len(chunks) >= 2
    # the second chunk should contain some tail text from the end of the first chunk
    tail_of_first = chunks[0][-50:]
    assert any(tail_of_first[-20:] in c for c in chunks[1:])


def test_constants_match_plan():
    assert MAX_CHUNK_CHARS == 1800
    assert OVERLAP_CHARS == 200
