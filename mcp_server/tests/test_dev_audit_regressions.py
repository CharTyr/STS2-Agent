from __future__ import annotations

import asyncio
import http.client
import unittest
from unittest.mock import MagicMock, patch
from urllib.error import HTTPError

from sts2_mcp.client import Sts2ApiError, Sts2Client
from sts2_mcp.state_views import diff_state
from sts2_mcp.server import create_server

# Explicit, so no test depends on a game running on the machine: without one the client probes
# local instances through the same patched urlopen these tests count calls on.
BASE_URL = "http://127.0.0.1:8080"


class DevAuditRegressionTests(unittest.TestCase):
    def test_registered_diff_tool_executes_in_every_profile(self) -> None:
        for profile in ("guided", "layered", "full"):
            with self.subTest(profile=profile):
                server = create_server(client=Sts2Client(base_url=BASE_URL), tool_profile=profile)
                tool = asyncio.run(server.get_tool("diff_state"))
                result = tool.fn(before={"hp": 5}, after={"hp": 4})
                self.assertEqual(result["changes"], [{"path": "hp", "before": 5, "after": 4}])

    def test_diff_exact_cap_is_complete(self) -> None:
        self.assertFalse(diff_state({"a": 0, "z": 3}, {"a": 1, "z": 3}, limit=1)["truncated"])

    def test_diff_depth_limit_is_explicit(self) -> None:
        before, after = 0, 1
        for _ in range(15):
            before, after = {"child": before}, {"child": after}
        self.assertTrue(diff_state(before, after)["truncated"])

    def test_diff_empty_object_is_not_string(self) -> None:
        self.assertEqual(diff_state({"a": {}}, {"a": "{}"})["change_count"], 1)

    def test_diff_literal_keys_do_not_collide(self) -> None:
        result = diff_state({"a.b": 1, "a": {"b": 2}}, {"a.b": 3, "a": {"b": 2}})
        self.assertEqual(result["change_count"], 1)
        self.assertEqual(result["changes"][0]["path"], '["a.b"]')

    def test_diff_unicode_paths_match_native(self) -> None:
        pairs = [('茶', '["\\u8336"]'), ('🙂', '["\\ud83d\\ude42"]'), ('\u2028', '["\\u2028"]'), ('\\uABCD', '["\\\\uABCD"]'), ('a\nb', '["a\\nb"]')]
        for name, expected in pairs:
            with self.subTest(name=name):
                self.assertEqual(diff_state({name: 0}, {name: 1})["changes"][0]["path"], expected)

    def test_stream_read_transport_errors_are_structured(self) -> None:
        for error in (ConnectionResetError("reset"), http.client.IncompleteRead(b"partial", 20)):
            with self.subTest(error=type(error).__name__):
                response = MagicMock()
                response.__enter__.return_value = response
                response.readline.side_effect = error
                with patch("sts2_mcp.client.request.urlopen", return_value=response):
                    with self.assertRaises(Sts2ApiError) as raised:
                        list(Sts2Client(base_url=BASE_URL).iter_events())
                self.assertEqual(raised.exception.code, "connection_error")
                self.assertTrue(raised.exception.retryable)

    def test_connect_timeout_surfaces_for_polling_fallback(self) -> None:
        with patch("sts2_mcp.client.request.urlopen", side_effect=TimeoutError("connect timed out")) as opened:
            with self.assertRaises(Sts2ApiError) as raised:
                Sts2Client(base_url=BASE_URL).wait_for_event(timeout=1.0)
        self.assertEqual(opened.call_count, 1)
        self.assertEqual(raised.exception.details["kind"], "connect_timeout")

    def test_http_error_with_unreadable_body_stays_structured(self) -> None:
        body = MagicMock()
        body.read.side_effect = ConnectionResetError("body reset")
        failure = HTTPError("http://127.0.0.1/events/stream", 503, "unavailable", {}, body)
        with patch("sts2_mcp.client.request.urlopen", side_effect=failure):
            with self.assertRaises(Sts2ApiError) as raised:
                list(Sts2Client(base_url=BASE_URL).iter_events())
        self.assertEqual(raised.exception.status_code, 503)

    def test_open_timeout_is_capped_by_overall_deadline(self) -> None:
        response = MagicMock()
        response.__enter__.return_value = response
        response.readline.return_value = b""
        with patch("sts2_mcp.client.time.monotonic", return_value=10.0), \
             patch("sts2_mcp.client.request.urlopen", return_value=response) as opened:
            self.assertEqual(list(Sts2Client(base_url=BASE_URL).iter_events(read_timeout=90.0, deadline=10.25)), [])
        self.assertEqual(opened.call_args.kwargs["timeout"], 0.25)

    def test_repeated_eof_reconnects_back_off(self) -> None:
        # A clock that also progresses per read makes the old busy-loop test terminate.
        now = [0.0]
        sleeps = []
        response = MagicMock()
        response.__enter__.return_value = response
        def eof():
            now[0] += 0.01
            return b""
        response.readline.side_effect = eof
        def sleep(seconds):
            sleeps.append(seconds)
            now[0] += seconds
        with patch("sts2_mcp.client.request.urlopen", return_value=response) as opened, \
             patch("sts2_mcp.client.time.monotonic", side_effect=lambda: now[0]), \
             patch("sts2_mcp.client.time.sleep", side_effect=sleep):
            self.assertIsNone(Sts2Client(base_url=BASE_URL).wait_for_event(timeout=0.3))
        self.assertGreater(len(sleeps), 0)
        self.assertLessEqual(opened.call_count, 4)
        self.assertLessEqual(now[0], 0.31)

    def test_game_data_rejects_path_traversal_and_handles_dirty_items(self) -> None:
        from sts2_mcp import game_data

        game_data._reset_game_data_cache()
        try:
            with self.assertRaises(KeyError):
                game_data._validate_collection_name("../state")

            # Empty item_ids still validates collection before returning.
            with self.assertRaises(KeyError):
                game_data.get_game_data_items_fields("../state", "", None)

            # Non-dict items in collection list are skipped safely, and case/whitespace normalized.
            with patch.object(game_data, "_load_game_data_collection", return_value=["bad", {"id": "STRIKE", "name": "Strike"}]):
                idx = game_data._ensure_game_data_index(" CARDS ")
                self.assertIn("STRIKE", idx)
                self.assertEqual(game_data._lookup_game_data_item(idx, " strike ")["name"], "Strike")
        finally:
            game_data._reset_game_data_cache()

    def test_client_api_error_non_ok_and_expired_deadline(self) -> None:
        client = Sts2Client(base_url=BASE_URL)
        # _build_api_error must not crash with AssertionError if payload has ok=True.
        err = client._build_api_error(500, b'{"ok": true, "data": {}}')
        self.assertEqual(err.code, "invalid_response")

        # Expired deadline returns cleanly without opening a socket.
        with patch("sts2_mcp.client.time.monotonic", return_value=100.0), \
             patch("sts2_mcp.client.request.urlopen") as opened:
            self.assertEqual(list(client.iter_events(deadline=99.0)), [])
            opened.assert_not_called()

        # Connect timeout still raises even if deadline expired during urlopen.
        now = [10.0]
        def slow_connect(*_args, **_kwargs):
            now[0] = 20.0
            raise TimeoutError("connect timed out")
        with patch("sts2_mcp.client.time.monotonic", side_effect=lambda: now[0]), \
             patch("sts2_mcp.client.request.urlopen", side_effect=slow_connect):
            with self.assertRaises(Sts2ApiError) as raised:
                client.wait_for_event(timeout=1.0)
        self.assertEqual(raised.exception.details["kind"], "connect_timeout")

    def test_play_tools_settled_state_exception_returns_unsettled_and_preserves_4xx_fields(self) -> None:
        from sts2_mcp.play_tools import execute_plan_act

        state = {
            "screen": "COMBAT",
            "turn": 1,
            "available_actions": ["play_card", "end_turn"],
            "combat": {
                "player": {"hp": "50/80"},
                "hand": [
                    {"i": 0, "cid": 1, "line": "Strike", "playable": True, "targets": [0]},
                    {"i": 1, "cid": 2, "line": "Defend", "playable": True, "targets": []},
                ],
                "enemies": [{"i": 0, "hp": "20/20", "alive": True, "hittable": True}],
            },
        }
        client = MagicMock()
        client.get_state.side_effect = [state, RuntimeError("bridge dropped")]
        client.execute_action.return_value = {"action": "play_card", "status": "pending", "stable": False, "state": state}
        res = execute_plan_act(client, "guided", "play_card", card_cid=1, target_index=0, then=[{"action": "end_turn"}])
        self.assertEqual(res["plan"]["stop_reason"], "unsettled")
        self.assertEqual(res["plan"]["executed"], 1)

        # Follow-up 4xx rejection preserves retryable and details.
        client2 = MagicMock()
        client2.get_state.return_value = state
        client2.execute_action.side_effect = [
            {"action": "play_card", "status": "completed", "stable": True, "state": state},
            Sts2ApiError(409, "invalid_target", "bad target", details={"slot": 1}, retryable=True),
        ]
        res2 = execute_plan_act(client2, "guided", "play_card", card_cid=1, target_index=0, then=[{"action": "play_card", "card_cid": 2}])
        step_err = res2["plan"]["steps"][1]["error"]
        self.assertTrue(step_err["retryable"])
        self.assertEqual(step_err["details"], {"slot": 1})

    def test_state_diet_slims_outcome_unknown_reconciliation_state(self) -> None:
        from sts2_mcp.state_diet import SessionStateDedup

        dedup = SessionStateDedup()
        compact = {
            "screen": "COMBAT",
            "run_id": "r1",
            "shop": None,
            "run": {"deck": [{"card_id": "STRIKE", "count": 5}], "gold": 100},
            "glossary": {"弱化": "伤害降低"},
            "combat": {"hand": [], "enemies": []},
        }
        dedup.apply_to_state(compact, full_state=False)
        envelope = {
            "status": "outcome_unknown",
            "error": {"code": "outcome_unknown", "message": "timeout"},
            "reconciliation": {"state": compact},
        }
        slimmed = dedup.apply_to_act_result(envelope, raw_state=False)
        recon_state = slimmed["reconciliation"]["state"]
        self.assertNotIn("shop", recon_state)
        self.assertTrue(recon_state["run"]["deck_unchanged"])
        self.assertTrue(recon_state["glossary_unchanged"])

    def test_discovery_skips_bad_status_line(self) -> None:
        import json
        import os
        import tempfile
        from pathlib import Path
        from sts2_mcp import discovery

        with tempfile.TemporaryDirectory() as tmp:
            hint_path = Path(tmp) / "sts2-ai-agent-instance-9999.json"
            hint_path.write_text(json.dumps({"process_id": os.getpid(), "api_port": 18080, "instance_role": "human"}), encoding="utf-8")
            with patch.dict(os.environ, {}, clear=False), \
                 patch.object(discovery.tempfile, "gettempdir", return_value=tmp), \
                 patch.object(discovery, "_process_alive", return_value=True), \
                 patch("sts2_mcp.discovery.request.urlopen", side_effect=http.client.BadStatusLine("HTTP/0.9")):
                os.environ.pop("STS2_API_INSTANCE", None)
                url = discovery.discover_base_url()
        self.assertEqual(url, BASE_URL)

    def test_knowledge_bounds_paths_normalizes_star_keys_and_anchors_headings(self) -> None:
        import tempfile
        import threading
        from pathlib import Path
        from sts2_mcp import knowledge

        # Dense 6-layer DAG (3^6 = 729 paths) must stay bounded by max_paths.
        nodes_by_coord = {}
        for row in range(6):
            for col in range(3):
                children = [{"col": c, "row": row + 1} for c in range(3)] if row < 5 else []
                nodes_by_coord[(col, row)] = {"col": col, "row": row, "node_type": "MONSTER", "children": children}
        paths = knowledge._enumerate_paths(nodes_by_coord, (0, 0), max_depth=10, max_paths=5)
        self.assertEqual(len(paths), 5)

        # cultist*4 normalizes to cultist_x4 (groups/cultist_x4.md).
        self.assertEqual(knowledge._normalize_combat_key("cultist*4"), "cultist_x4")

        # _append_section_line ignores prose mentioning '## Observations' and handles heading at EOF without newline.
        doc = "# Title\n\nNotes mention ## Observations inline.\n\n## Observations"
        updated = knowledge._append_section_line(doc, "Observations", "entry-1")
        self.assertIn("## Observations\n- entry-1\n", updated)
        self.assertIn("Notes mention ## Observations inline.", updated)

        # Concurrent threads append safely without losing entries.
        with tempfile.TemporaryDirectory() as tmp:
            kb = knowledge.Sts2KnowledgeBase(root_dir=Path(tmp))
            errors: list[Exception] = []
            def worker(idx: int) -> None:
                try:
                    kb.append_combat_note_by_key(combat_key="cultist*2", note=f"note-{idx}")
                except Exception as exc:  # noqa: BLE001
                    errors.append(exc)
            threads = [threading.Thread(target=worker, args=(i,)) for i in range(8)]
            for t in threads:
                t.start()
            for t in threads:
                t.join(timeout=10)
            self.assertEqual(errors, [])
            entry = kb.resolve_combat_entry_by_key("cultist*2", create_if_missing=False)
            self.assertEqual(entry.path.name, "cultist_x2.md")
            self.assertEqual(entry.path.parent.name, "groups")
            for i in range(8):
                self.assertIn(f"note-{i}", entry.content)

    def test_server_passive_action_signature_and_timeout_clamp(self) -> None:
        from sts2_mcp.server import _action_signature, _clamp_timeout

        self.assertEqual(_action_signature(["discard_potion", "save_and_quit"]), "")
        self.assertEqual(_action_signature(["save_and_quit", "end_turn"]), "end_turn")
        self.assertEqual(_clamp_timeout(float("nan"), 10.0), 10.0)
        self.assertEqual(_clamp_timeout(float("inf"), 10.0), 10.0)
        self.assertEqual(_clamp_timeout(99999.0, 10.0), 120.0)
        self.assertEqual(_clamp_timeout(-5.0, 10.0), 0.1)

    def test_scene_guidance_escaped_pipes_and_lowercase_screen(self) -> None:
        from sts2_mcp.scene_guidance import _read_reference, _strategy_path, _table_rows, repo_root, strategy_for_screen

        rows = _table_rows(
            "| Event | Option | Handler | Effect | Cost | Risk | Continuation |\n"
            "| --- | --- | --- | --- | --- | --- | --- |\n"
            "| E1 | OPT | OnOpt | Gain A \\| B | none | safe | end |\n"
        )
        self.assertEqual(rows, [["E1", "OPT", "OnOpt", "Gain A | B", "none", "safe", "end"]])
        md = _read_reference(_strategy_path(repo_root()))
        self.assertTrue(md)
        self.assertEqual(strategy_for_screen(md, "combat"), strategy_for_screen(md, "COMBAT"))

    def test_client_get_game_data_collection_uses_url_parse_quote(self) -> None:
        response = MagicMock()
        response.__enter__.return_value = response
        response.read.return_value = b'{"ok":true,"data":{"collection":"cards","items":[{"id":"STRIKE"}]}}'
        with patch("sts2_mcp.client.request.urlopen", return_value=response) as opened:
            payload = Sts2Client(base_url=BASE_URL).get_game_data_collection("cards")
        self.assertEqual(payload["collection"], "cards")
        self.assertEqual(payload["items"][0]["id"], "STRIKE")
        req = opened.call_args.args[0]
        self.assertEqual(req.full_url, f"{BASE_URL}/data/cards")

    def test_server_get_game_data_item_validates_collection_before_empty_id(self) -> None:
        client = MagicMock()
        server = create_server(client=client, tool_profile="guided")
        tool = asyncio.run(server.get_tool("get_game_data_item"))

        bad_collection = tool.fn(collection="../state", item_id="")
        self.assertIsInstance(bad_collection, dict)
        self.assertEqual(bad_collection["error"]["code"], "collection_not_found")
        client.get_game_data_collection.assert_not_called()

        empty_id = tool.fn(collection="cards", item_id="   ")
        self.assertIsNone(empty_id)
        client.get_game_data_collection.assert_not_called()

    def test_knowledge_cross_instance_writes_and_readonly_no_lock_file(self) -> None:
        import tempfile
        import threading
        from pathlib import Path
        from sts2_mcp import knowledge

        with tempfile.TemporaryDirectory() as tmp:
            missing_root = Path(tmp) / "uncreated"
            ro_kb = knowledge.Sts2KnowledgeBase(root_dir=missing_root)
            entry = ro_kb.resolve_combat_entry_by_key("jaw_worm", create_if_missing=False)
            self.assertFalse(entry.exists)
            self.assertFalse(missing_root.exists())

            shared_root = Path(tmp) / "shared"
            errors: list[Exception] = []

            def worker(idx: int) -> None:
                try:
                    inst = knowledge.Sts2KnowledgeBase(root_dir=shared_root)
                    inst.append_combat_note_by_key(combat_key="jaw_worm", note=f"cross-inst-{idx}")
                except Exception as exc:  # noqa: BLE001
                    errors.append(exc)

            threads = [threading.Thread(target=worker, args=(i,)) for i in range(6)]
            for t in threads:
                t.start()
            for t in threads:
                t.join(timeout=10)
            self.assertEqual(errors, [])
            final_entry = knowledge.Sts2KnowledgeBase(root_dir=shared_root).resolve_combat_entry_by_key(
                "jaw_worm",
                create_if_missing=False,
            )
            self.assertTrue(final_entry.exists)
            for i in range(6):
                self.assertIn(f"cross-inst-{i}", final_entry.content)


if __name__ == "__main__":
    unittest.main()
