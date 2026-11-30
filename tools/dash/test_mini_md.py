"""Regression (REQ-0016): mini_md renders pipe tables (the final audit and the review guide use them)."""
import importlib.util, pathlib
spec = importlib.util.spec_from_file_location("gen", pathlib.Path(__file__).with_name("gen.py"))
gen = importlib.util.module_from_spec(spec); spec.loader.exec_module(gen)

def test_pipe_table_renders_header_and_rows():
    html = gen.mini_md("前文\n\n| 節 | 判定 |\n|---|---|\n| 3.5 | `検証` |\n| 3.6 | 矛盾 |\n\n- 後の箇条書き")
    assert "<table class=mdtable>" in html and html.count("<tr>") == 3
    assert "<th>節</th>" in html and "<td>3.6</td>" in html and "<code>" in html
    assert "---" not in html and html.index("</table>") < html.index("<ul>")

def test_table_at_end_is_closed_and_lists_still_work():
    html = gen.mini_md("- a\n- b\n| x | y |\n|---|---|\n| 1 | 2 |")
    assert html.endswith("</table></div>") and "<li>a</li>" in html


def test_user_wait_stays_open_after_the_req_is_done():
    """REQ-0017: a blocked item waiting on the user is closed only by an explicit 解決, not by the REQ's done."""
    ev = [{"req": "R1", "kind": "blocked", "msg": "ユーザー待ち：APIキー"}, {"req": "R1", "kind": "blocked", "msg": "衝突"},
          {"req": "R1", "kind": "done", "msg": "完了"}]
    st = [(e["msg"], r is None) for e, r in gen.open_blocked(ev)]
    assert st == [("ユーザー待ち：APIキー", True), ("衝突", False)]
    ev.append({"req": "R1", "kind": "progress", "msg": "解決：キーを受け取りました"})
    assert all(r is not None for _, r in gen.open_blocked(ev))
