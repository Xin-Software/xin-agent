# /// script
# requires-python = ">=3.10"
# dependencies = ["textual==8.2.8", "websocket-client==1.9.0"]
# ///
"""Run with uv run --script tests/tui_smoke.py after publishing the native AI host."""
import asyncio
import json
import os
from pathlib import Path
import sys
import tempfile
from unittest.mock import patch

from textual.widgets import Button, Checkbox, Input, Select, Static

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "clients"))
from xin_tui import ExecutionTree, Journal, display_text
from connections import open_service
from xin_transport import request
from client_fixture import XinApp
from workflow_authoring import row, route


async def until(pilot, condition):
    for _ in range(120):
        await pilot.pause(.1)
        if condition():
            return
    raise AssertionError("Timed out waiting for the UI")


async def exercise():
    field_value = "approved through the terminal"
    first = XinApp()
    async with first.run_test(size=(80, 24)) as pilot:
        await pilot.click("#demo")
        await until(pilot, lambda: first.ws and first.query_one("#workspace").display)
        await pilot.click("#new")
        first.screen.query_one(Select).value = "confirm"
        await pilot.click("#create")
        await until(pilot, lambda: first.session_id)
        field = first.query_one("#prompt", Input)
        field.value = field_value
        field.focus()
        await pilot.press("enter")
        await until(pilot, lambda: first.decision)
        # This near-final animation frame used to produce a CSS offset in scientific notation.
        first.drawer_fraction = 0.9999999819479166
        assert first.query_one("#drawer").styles.offset.x.value < .001
        first.drawer_fraction = 0.0
        await pilot.press("f4")
        await until(pilot, lambda: first.drawer_fraction == 1)
        await pilot.press("f4")
        await until(pilot, lambda: not first.query_one("#drawer").display)
        assert not field.display and first.query_one("#choice").display
        choice = first.query_one("#choice", Select)
        choice.focus()
        await pilot.press("enter", "down", "enter")
        await first.action_reload()
        assert choice.value == "approve"
        await pilot.click("#reply")
        await until(pilot, lambda: str(first.query_one("#result", Static).content) == field_value)
        assert field.display and not first.query_one("#choice").display
        assert first.cursor > 0
        session, run = first.session_id, first.run_id
    assert first.fixture.process.poll() is not None

    second = XinApp()
    async with second.run_test(size=(80, 24)) as pilot:
        await pilot.click("#demo")
        await until(pilot, lambda: second.run_id == run)
        assert second.session_id == session
        for workflow, answer in [("choice", "review"), ("text", "A written reply"), ("structured", "42")]:
            await second.create_session({"workflow": workflow})
            prompt = second.query_one("#prompt", Input)
            prompt.value = "Ask me"
            await pilot.press("enter")
            await until(pilot, lambda: second.decision)
            assert not prompt.display
            if workflow == "choice":
                second.query_one("#choice", Select).value = answer
                await pilot.click("#reply")
            else:
                field = second.query_one("#answer", Input)
                assert field.display
                field.value = answer
                await second.action_reload()
                assert field.value == answer
                field.focus()
                await pilot.press("enter")
            await until(pilot, lambda: "completed" in str(second.query_one("#heading", Static).content))
            result = str(second.query_one("#result", Static).content)
            assert (json.loads(result)["answer"] if workflow == "structured" else result) == answer
            assert prompt.display
        await second.create_session({"workflow": "confirm"})
        prompt.value = "Check authorization"
        await pilot.press("enter")
        await until(pilot, lambda: second.decision)
        with patch.object(second, "local_operator", return_value=""):
            second.query_one("#choice", Select).value = "reject"
            await pilot.click("#reply")
            credential = second.query_one("#operator", Input)
            assert credential.display and credential.password and not prompt.display
            credential.value = second.fixture.operator_token
            credential.focus()
            await pilot.press("enter")
            await until(pilot, lambda: "cancelled" in str(second.query_one("#heading", Static).content))
            assert prompt.display and not credential.value
        # Prepare published fixtures independently of the terminal runner.
        def publish(graph):
            ws = open_service(second.endpoint, second.fixture.operator_token)
            try:
                draft = request(ws, "workflow/manage/save", dict(id=graph["id"], revision=0, design=graph))
                return request(ws, "workflow/manage/publish", dict(id=graph["id"], published=None, revision=draft["revision"]))
            finally:
                ws.close()
        entry = row("entry", "Text input", "Enter request", [route("done", "Done", "review")])
        question = row("review", "Text input", "Review the request", [route("done", "Done", "$finish")])
        child = publish(dict(id="ui-child", title="Child review", start="entry", rows=[entry, question],
                                   callable=dict(description="Ask the reviewer", input={"type":"string"}, output={"type":"string"}, grants=[])))
        invoke = dict(row("review", "Call workflow", "{{input}}", [route("done", "Done", "$finish")]),
                      tools=["workflow:ui-child@" + child["basis"]])
        publish(dict(id="ui-parent", title="Parent", start="entry", rows=[entry, invoke]))
        await second.create_session({"workflow":"ui-parent"})
        second.query_one("#prompt", Input).value = "Review this"
        await second.send()
        await until(pilot, lambda: second.decision)
        parent_id = second.run_id
        child_id = second.decision["runId"]
        assert parent_id != child_id
        inspector = ExecutionTree(second.rpc, parent_id)
        await second.push_screen(inspector)
        await until(pilot, lambda: parent_id in inspector.loaded)
        child_node, = [n for n in inspector.query_one("#execution-tree").root.children if n.data == child_id]
        child_node.expand()
        await until(pilot, lambda: child_id in inspector.loaded)
        assert "suspended" in child_node.label.plain
        await pilot.press("escape")
        second.query_one("#answer", Input).value = "Reviewed"
        await second.submit_reply()
        await until(pilot, lambda: second.run_id == parent_id and "completed" in str(second.query_one("#heading").content))
        assert "Reviewed" in str(second.query_one("#result").content)
        journal = Journal(second.rpc, parent_id)
        await second.push_screen(journal)
        await until(pilot, lambda: "execution.completed" in str(journal.query_one("#journal-page").content))
        await pilot.press("escape")
        current = second.session_id
        tree = ExecutionTree(second.rpc, second.run_id)
        await second.push_screen(tree)
        await until(pilot, lambda: second.run_id in tree.loaded)
        await pilot.press("escape")
        await pilot.press("f2")
        second.screen.query_one("#property-0", Input).value = "Review notes"
        second.screen.query_one("#property-1", Checkbox).value = True
        second.screen.query_one("#apply-form", Button).press()
        await until(pilot, lambda: current not in second.sessions)
        await second.action_archives()
        assert second.sessions[current]["title"] == "Review notes"
        assert (await second.rpc("session/get", sessionId=current))["archived"]
        await second.action_archives()
        seen = second.session_id
        second.ws.shutdown()
        await second.guarded(second.refresh_sessions)
        await until(pilot, lambda: second.ws and second.session_id == seen)
        assert "�" in display_text("[bold]ok\x1b[31m\u202e")
        await pilot.click("#connection")
        second.query_one("#token", Input).value = "wrong-token"
        await pilot.click("#connect")
        await until(pilot, lambda: "401" in str(second.query_one("#status", Static).content))
        assert not second.ws
    assert second.fixture.process.poll() is not None


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory, patch.dict(os.environ, XDG_STATE_HOME=directory):
        asyncio.run(exercise())
    print("TUI smoke passed")
