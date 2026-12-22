from app.rag.retrieve import rrf_merge


def test_rrf_merge_single_list_preserves_order():
    ranked = rrf_merge([["a", "b", "c"]])
    ids = [i for i, _ in ranked]
    assert ids == ["a", "b", "c"]


def test_rrf_merge_combines_two_lists():
    vector_rank = ["a", "b", "c"]
    keyword_rank = ["b", "a", "d"]
    merged = rrf_merge([vector_rank, keyword_rank])
    ids = [i for i, _ in merged]

    # "a" and "b" appear near the top of both lists, so they should outrank "c" and "d",
    # which only appear in one list each.
    assert ids.index("a") < ids.index("c")
    assert ids.index("b") < ids.index("d")
    assert set(ids) == {"a", "b", "c", "d"}


def test_rrf_merge_item_in_both_lists_beats_item_in_one():
    # "x" is #1 in both lists; "y" is #1 in only one list -- "x" must win.
    merged = rrf_merge([["x", "y"], ["x", "z"]])
    ids = [i for i, _ in merged]
    assert ids[0] == "x"


def test_rrf_merge_boost_reorders_tiebreak():
    # "a" and "b" tie (each appears once, at the same rank, in separate lists).
    merged_no_boost = rrf_merge([["a"], ["b"]])
    scores_no_boost = dict(merged_no_boost)
    assert scores_no_boost["a"] == scores_no_boost["b"]

    merged_boosted = rrf_merge([["a"], ["b"]], boost_ids={"b"}, boost_factor=2.0)
    scores_boosted = dict(merged_boosted)
    assert scores_boosted["b"] > scores_boosted["a"]
    ids = [i for i, _ in merged_boosted]
    assert ids[0] == "b"


def test_rrf_merge_empty_lists():
    assert rrf_merge([]) == []
    assert rrf_merge([[], []]) == []
