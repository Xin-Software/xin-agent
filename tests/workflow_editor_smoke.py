# /// script
# dependencies = ["textual==8.2.8","websocket-client==1.9.0"]
# ///
"""Compose, try, and publish a reviewer via the Textual controls."""

import asyncio
import os
import tempfile
from unittest.mock import patch

from textual.widgets import Input, Select, TextArea, Button, OptionList
from tui_smoke import XinApp, until
from workflow_editor import WorkflowEditor
from workflow_forms import Contract


async def exercise():
    app = XinApp()
    async with app.run_test(size=(120, 42)) as pilot:
        await pilot.click("#demo")
        await until(pilot, lambda: app.ws and app.query_one("#workspace").display)
        await pilot.click("#manage")
        await until(pilot, lambda: isinstance(app.screen, WorkflowEditor) and getattr(app.screen, "descriptors", None))
        editor = app.screen

        def widget(key, typ=None):
            return (
                editor.query_one("#edit-" + key, typ)
                if typ
                else editor.query_one("#edit-" + key)
            )

        async def press(key):
            widget(key, Button).press()
            await pilot.pause(0.15)

        async def select(key, value):
            widget(key, Select).value = value
            await pilot.pause(0.12)

        async def append(kind, title, prompt):
            await select("kind", kind)
            await press("append")
            widget("block-title", Input).value = title
            widget("text", TextArea).text = prompt
            await pilot.pause(0.6)
            return editor.row["id"]

        nested = {"description": "Read fields", "input": {"type": "object", "properties": {
            "items": {"type": "array", "items": {"type": "boolean"}}}}, "output": {"type": "number"}, "grants": []}
        contract = Contract(nested, [])
        await app.push_screen(contract)
        await pilot.pause()
        for _ in range(2):
            contract.query_one("#field-open", Button).press()
            await pilot.pause()
        assert contract.node() == {"type": "boolean"} and contract.value == nested
        await pilot.press("escape")
        await select("template", "Callable workflow")
        widget("id", Input).value = "editor-callable"
        await press("create")
        await press("contract")
        app.screen.query_one("#call-description", Input).value = "Return a text message"
        app.screen.query_one("#apply", Button).press()
        await pilot.pause(.6)
        await press("check")
        assert "Valid workflow" in str(editor.query_one("#edit-state").content)
        await press("publish")
        app.screen.query_one("#proceed", Button).press()
        await until(pilot, lambda: editor.record.get("published"))
        await select("template", "Blank")
        widget("id", Input).value = "editor-review"
        await press("create")
        name = await append("Text input", "Filename", "Which file?")
        agent = await append(
            "Agent", "Review", "Review {{" + name + ".answer}}: {{input}}"
        )
        decision = await append("Choice", "Review findings", "{{" + agent + ".result}}")
        widget("label", Input).value = "Accept"
        widget("value", Input).value = "{{" + agent + ".result}}"
        await select("route", editor.row["routes"][1]["id"])
        widget("label", Input).value = "Revise"
        feedback = await append("Text input", "Feedback", "What should change?")
        await select("target", agent)
        listing = widget("rows", OptionList)
        listing.highlighted = listing.get_option_index(decision)
        listing.action_select()
        await pilot.pause()
        await select("route", editor.row["routes"][1]["id"])
        await select("target", feedback)
        await press("check")
        assert "Valid workflow" in str(editor.query_one("#edit-state").content), (
            editor.query_one("#edit-state").content
        )
        await press("try")
        app.screen.query_one("#proceed", Button).press()
        await until(pilot, lambda: app.preview and app.session_id == app.preview
                    and not app.query_one("#send", Button).disabled)
        app.query_one("#prompt", Input).value = "README.md"
        app.query_one("#send", Button).press()
        previous_interaction = None
        for reply, is_choice in [("Revise", True), ("Look more closely", False), ("Accept", True)]:
            def expected_request():
                request = app.decision
                return (request and request["interactionId"] != previous_interaction
                        and (reply in request["options"] if is_choice else not request["options"]))

            try:
                await until(pilot, expected_request)
            except AssertionError as exc:
                raise AssertionError(
                    f"Waiting for {reply!r}; heading={app.query_one('#heading').content!s}, "
                    f"status={app.query_one('#status').content!s}, result={app.query_one('#result').content!s}"
                ) from exc
            previous_interaction = app.decision["interactionId"]
            if is_choice:
                app.query_one("#choice", Select).value = reply
            else:
                app.query_one("#answer", Input).value = reply
            app.query_one("#reply", Button).press()
        await until(
            pilot, lambda: "completed" in str(app.query_one("#heading").content)
        )
        assert "Look more closely" in str(app.query_one("#result").content)
        app.query_one("#manage", Button).press()
        await until(pilot, lambda: not app.preview)
        app.query_one("#manage", Button).press()
        await until(pilot, lambda: isinstance(app.screen, WorkflowEditor)
                    and "editor-review" in getattr(app.screen, "catalog", {}).get("workflows", []))
        editor = app.screen
        await select("catalog", "editor-review")
        await press("publish")
        app.screen.query_one("#proceed", Button).press()
        await until(pilot, lambda: editor.record.get("published"))
        await press("close")
        assert any(w["name"] == "editor-review" for w in await app.rpc("workflow/list"))
        await app.create_session({"workflow": "editor-review"})
        assert app.query_one("#prompt", Input).placeholder == "Which file?"
        app.query_one("#prompt", Input).value = "another-file.md"
        app.query_one("#send", Button).press()
        await until(pilot, lambda: app.decision and "Accept" in app.decision["options"])
        app.query_one("#choice", Select).value = "Accept"
        app.query_one("#reply", Button).press()
        await until(
            pilot, lambda: "completed" in str(app.query_one("#heading").content)
        )
        await until(pilot, lambda: not app.active_run)
        assert "another-file.md" in str(app.query_one("#result").content)


if __name__ == "__main__":
    with (
        tempfile.TemporaryDirectory() as state,
        patch.dict(os.environ, XDG_STATE_HOME=state),
    ):
        asyncio.run(exercise())
    print("Workflow editor smoke passed")
