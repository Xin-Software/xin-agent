# /// script
# dependencies = ["playwright==1.59.0"]
# ///
"""Browser qualification using supplied independent production executables."""

import argparse
from contextlib import ExitStack
import os
import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time
from urllib.request import urlopen
from playwright.sync_api import sync_playwright, expect


class Model(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def send_json(self, body):
        data = json.dumps(body).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self.send_json({"data": [{"id": "test-chat"}]})

    def do_POST(self):
        query = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.send_json(
            {
                "id": "test",
                "object": "chat.completion",
                "created": 1,
                "model": query["model"],
                "choices": [
                    {
                        "index": 0,
                        "message": {"role": "assistant", "content": "Recorded reply"},
                        "finish_reason": "stop",
                    }
                ],
                "usage": {
                    "prompt_tokens": 8,
                    "completion_tokens": 2,
                    "total_tokens": 10,
                },
            }
        )


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def launch(stack, args, **kwargs):
    proc = subprocess.Popen(args, **kwargs)

    def stop():
        proc.terminate()
        proc.wait(timeout=15)

    stack.callback(stop)
    return proc


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("web", type=Path)
    parser.add_argument("server", type=Path)
    parser.add_argument("--screenshots", type=Path)
    parser.add_argument("--tool-package", type=Path, help="Exercise the independent registered-tool testing journey")
    parser.add_argument("--chromium")
    parser.add_argument("--tls-gateway", type=Path)
    parser.add_argument("--without-model-prompts", action="store_true", help="qualify a server predating model prompt capture")
    parser.add_argument("--module", action="store_true")
    parser.add_argument(
        "--without-topology",
        action="store_true",
        help="qualify a previous release without execution-topology",
    )
    args = parser.parse_args()
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        runner, operator = secrets.token_hex(32), secrets.token_hex(32)
        port = free_port()
        endpoint = f"http://127.0.0.1:{port}"
        log = stack.enter_context((root / "server.log").open("w"))
        env = dict(
            os.environ,
            XIN_STATE=str(root / "state"),
            XIN_WORKFLOWS=str(root / "workflows"),
            XIN_RUNNER_TOKEN=runner,
            XIN_OPERATOR_TOKEN=operator,
            XIN_PORT=str(port),
            XIN_PROVIDER="fixture",
        )
        endpoint_fixture = ThreadingHTTPServer(("127.0.0.1", 0), Model)
        threading.Thread(target=endpoint_fixture.serve_forever, daemon=True).start()
        stack.callback(endpoint_fixture.server_close)
        stack.callback(endpoint_fixture.shutdown)
        env.update(
            Connections__testing__type="ollama",
            Connections__testing__base_url=f"http://127.0.0.1:{endpoint_fixture.server_port}/v1",
        )
        host_args = ["--grant"] if args.module else []
        if args.tool_package:
            env["XDG_CONFIG_HOME"] = str(root / "host-config")
            def admin(*options):
                subprocess.run([args.server.resolve(), "--admin", *options], env=env, cwd=root, check=True, stdout=log, stderr=log)
            admin("setup", "--non-interactive")
            config = root / "host-config/xin-agent/config.toml"
            with config.open("a") as file:
                file.write('\n[access]\noperator_grants=["tool/calculate_statistics","tool/uppercase","tool/word_count"]\n')
            host_args = ["--admin", "run", "--port", str(port)]
        server = launch(
            stack,
            [args.server.resolve(), *host_args],
            env=env,
            cwd=root,
            stdout=log,
            stderr=log,
        )
        for _ in range(200):
            try:
                urlopen(endpoint + "/health/ready", timeout=0.3).close()
                break
            except OSError:
                if server.poll() is not None:
                    raise RuntimeError((root / "server.log").read_text())
                time.sleep(0.05)
        client_env = dict(os.environ, XDG_CONFIG_HOME=str(root / "config"))
        address = endpoint
        if args.tls_gateway:
            cert = root / "gateway.pem"
            gateway = launch(
                stack,
                [args.tls_gateway.resolve(), endpoint, cert],
                stdout=subprocess.PIPE,
                text=True,
            )
            address = gateway.stdout.readline().strip()
            client_env["SSL_CERT_FILE"] = str(cert)
        start = time.monotonic()
        proc = launch(
            stack,
            [args.web.resolve(), "--no-browser", "--port", "0"],
            env=client_env,
            stdout=subprocess.PIPE,
            text=True,
        )
        proc.stdout.readline()
        proc.stdout.readline()
        entry = proc.stdout.readline().strip()

        def metrics(phase):
            status = Path(f"/proc/{proc.pid}/status").read_text().splitlines()
            print(
                phase,
                next(line for line in status if line.startswith("VmRSS")),
                flush=True,
            )

        print(f"Listening in {(time.monotonic() - start) * 1000:.1f} ms", flush=True)
        time.sleep(2)
        metrics("Idle")
        pw = stack.enter_context(sync_playwright())
        browser = pw.chromium.launch(executable_path=args.chromium)
        stack.callback(browser.close)
        context = browser.new_context(viewport={"width": 1460, "height": 900})
        page = context.new_page()
        page.set_default_timeout(5000)
        errors = []
        page.on("pageerror", lambda e: errors.append(str(e)))
        page.on("dialog", lambda dialog: dialog.accept())
        page.goto(entry)
        page.set_viewport_size({"width": 390, "height": 844})
        page.emulate_media(color_scheme="dark")
        expect(page.locator("html")).to_have_attribute("data-theme", "dark")
        page.get_by_label("Appearance").select_option("light")
        page.reload()
        expect(page.locator("html")).to_have_attribute("data-theme", "light")
        assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        page.set_viewport_size({"width": 1460, "height": 900})
        page.get_by_label("Display name").fill("Development workstation")
        page.get_by_label("Server address").fill(address)
        page.get_by_label("Runner token").fill(runner)
        page.get_by_role("button", name="Save and connect").click()
        page.set_viewport_size({"width": 390, "height": 844})
        expect(page.get_by_role("navigation", name="Workspace")).to_be_visible()
        assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        page.set_viewport_size({"width": 1460, "height": 900})
        page.get_by_role("link", name="Unlock authoring").click()
        page.get_by_label("Operator token").fill(operator)
        page.get_by_role("button", name="Unlock operator access").click()

        def create(id, title, template):
            page.get_by_role("link", name="Create workflow").click()
            page.get_by_label("Workflow ID").fill(id)
            page.get_by_label("Title", exact=True).fill(title)
            page.get_by_label("Template", exact=True).select_option(template)
            expect(page.get_by_label("Provider connection")).to_have_count(0)
            expect(page.get_by_label("Model identifier")).to_have_count(0)
            page.get_by_role("button", name="Create draft").click()
            expect(page.locator("#feedback")).to_contain_text("Saved draft")
            if template == "Conversational agent":
                page.locator(".drawflow-node").filter(has_text="Assistant").click()
                page.get_by_label("Provider connection", exact=True).fill("testing")
                page.get_by_label("Provider connection", exact=True).press("Tab")
                page.get_by_label("Model identifier", exact=True).fill("test-chat")
                page.get_by_label("Model identifier", exact=True).press("Tab")

        if args.tool_package:
            page.get_by_role("link", name="Resources", exact=True).click()
            types = page.get_by_role("navigation", name="Resource types")
            expect(types.get_by_role("link", name="Tools", exact=True)).to_have_attribute("aria-current", "page")
            types.get_by_role("link", name="Activities", exact=True).click()
            expect(page.get_by_role("heading", name="Text input", exact=True)).to_be_visible()
            expect(page.get_by_text("Create a tool", exact=True)).to_have_count(0)
            page.reload()
            expect(types.get_by_role("link", name="Activities", exact=True)).to_have_attribute("aria-current", "page")
            page.go_back()
            expect(types.get_by_role("link", name="Tools", exact=True)).to_have_attribute("aria-current", "page")

            def create_tool(name, description):
                page.get_by_text("Create a tool", exact=True).click()
                form = page.locator("[data-tool-builder]")
                form.get_by_label("Tool name").fill(name)
                form.get_by_label("Description", exact=True).fill(description)
                return form

            form = create_tool("uppercase", "Convert a message to uppercase.")
            form.get_by_label("Python code").fill(
                'import json, sys\njson.dump({"result": json.load(sys.stdin)["text"].upper()}, sys.stdout)'
            )
            result = form.locator("[data-output-schema]")
            result.get_by_label("New field name").fill("unused")
            result.get_by_role("button", name="Add field").click()
            result.get_by_text("unused", exact=True).click()
            result.get_by_role("button", name="Remove field").last.click()
            form.get_by_role("button", name="Create tool", exact=True).click()
            expect(page.get_by_role("status")).to_contain_text("Registered uppercase")

            form = create_tool("word_count", "Count words.")
            form.get_by_label("Implementation", exact=True).select_option("command")
            form.get_by_label("Executable in /usr/bin").fill("no_such_xin_program")
            form.get_by_label("Arguments, one per line").fill("-w")
            form.get_by_label("Send input field to standard input").select_option("text")
            form.get_by_role("button", name="Create tool", exact=True).click()
            expect(form.get_by_role("alert")).to_contain_text("executable")
            expect(form.get_by_label("Tool name")).to_have_value("word_count")
            form.get_by_label("Executable in /usr/bin").fill("wc")
            form.get_by_role("button", name="Create tool", exact=True).click()
            expect(page.get_by_role("status")).to_contain_text("Registered word_count")
            form = create_tool("hello_script", "Print a greeting.")
            form.get_by_label("Implementation", exact=True).select_option("packaged")
            form.get_by_label("Executable file").set_input_files(dict(
                name="hello.sh", mimeType="text/plain", buffer=b"#!/bin/sh\nprintf hello"
            ))
            form.get_by_role("button", name="Create tool", exact=True).click()
            expect(page.get_by_role("status")).to_contain_text("Registered hello_script")

            page.get_by_text("Import an existing tool package", exact=True).click()
            page.get_by_label("Tool manifest").set_input_files(args.tool_package / "tool.toml")
            page.get_by_role("button", name="Register tool", exact=True).click()
            expect(page.get_by_role("status")).to_contain_text("Select the implementation file")
            page.get_by_text("Import an existing tool package", exact=True).click()
            page.get_by_label("Tool manifest").set_input_files(args.tool_package / "tool.toml")
            page.get_by_label("Implementation file").set_input_files(args.tool_package / "calculate.py")
            page.get_by_role("button", name="Register tool", exact=True).click()
            expect(page.get_by_role("status")).to_contain_text("Registered calculate_statistics")
            server.terminate()
            server.wait(timeout=15)
            server = launch(stack, [args.server.resolve(), *host_args], env=env, cwd=root, stdout=log, stderr=log)
            for _ in range(200):
                try:
                    urlopen(endpoint + "/health/ready", timeout=0.3).close()
                    break
                except OSError:
                    time.sleep(0.05)
            page.goto(page.url.split("?")[0])
            resources_url = page.url
            for tool, expected in [("uppercase", "HELLO WORLD"), ("word_count", "2")]:
                card = page.locator("article").filter(has=page.get_by_role("heading", name=tool, exact=True))
                card.get_by_role("button", name="Prepare tool test").click()
                page.get_by_label("text", exact=True).fill("hello world")
                page.get_by_label("text", exact=True).press("Tab")
                page.get_by_role("button", name="Run tool test").click()
                turn = page.locator(".turn").last
                expect(turn).to_contain_text(expected, timeout=15000)
                page.goto(resources_url)
            card = page.locator("article").filter(has=page.get_by_role("heading", name="calculate_statistics"))
            card.get_by_role("button", name="Prepare tool test").click()
            for i, value in enumerate(("2", "3", "10"), 1):
                page.get_by_role("button", name="Add item").click()
                page.get_by_label(f"values {i}", exact=True).fill(value)
                page.get_by_label(f"values {i}", exact=True).press("Tab")
            if args.screenshots:
                args.screenshots.mkdir(parents=True, exist_ok=True)
                page.screenshot(path=args.screenshots / "registered-tool.png", animations="disabled")
            page.get_by_role("button", name="Run tool test").click()
            expect(page.locator(".turn").last).to_contain_text("median", timeout=15000)
            page.get_by_role("link", name="Workflows", exact=True).click()
            create("tool-call-test", "Tool Call test", "Blank")
            page.get_by_role("button", name="Text input", exact=True).click()
            page.get_by_label("Prompt or value").fill("Enter the middle value")
            page.get_by_label("Prompt or value").press("Tab")
            entry = page.locator(".drawflow-node").filter(has_text="Entry · Text input")
            binding = "{{" + entry.get_attribute("data-row") + ".result}}"
            page.get_by_role("button", name="Tool Call", exact=True).click()
            page.get_by_label("Tool", exact=True).select_option("calculate_statistics")
            for i, value in enumerate(("2", "3", "10"), 1):
                page.get_by_role("button", name="Add item", exact=True).click()
                inp = page.get_by_label(f"values {i}", exact=True)
                inp.fill(value)
                inp.press("Tab")
            page.get_by_role("button", name="Bind values 2", exact=True).click()
            page.get_by_label("Bind values 2 to", exact=True).select_option(binding)
            entry.click()
            page.locator("#inspect summary").filter(has_text="done →").click()
            page.get_by_label("Destination").select_option(label="Tool Call")
            page.get_by_role("button", name="Validate", exact=True).click()
            expect(page.locator("#feedback")).to_contain_text("Validated")
            page.reload()
            page.locator(".drawflow-node").filter(has_text="Tool Call").click()
            expect(page.get_by_label("values 2 binding", exact=True)).to_have_value(binding)
            page.get_by_role("button", name="Publish", exact=True).click()
            expect(page.locator("#feedback")).to_contain_text("Published")
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option("tool-call-test")
            page.get_by_role("button", name="New session").click()
            page.get_by_label("Enter the middle value").fill("6")
            page.get_by_role("button", name="Send message").click()
            output = page.locator(".turn").last.locator(".markdown")
            expect(output).to_be_visible(timeout=15000)
            assert json.loads(output.inner_text()) == {"mean": 6, "median": 6}
            page.get_by_role("link", name="Workflows", exact=True).click()
            create("typed-tool-call", "Typed object input and property output", "Typed workflow")
            page.get_by_role("button", name="Tool Call", exact=True).click()
            page.get_by_label("Tool", exact=True).select_option("uppercase")
            page.get_by_label("Tool arguments mode").select_option("object")
            page.locator("#inspect summary").filter(has_text="text").first.click()
            page.get_by_label("text mode",exact=True).select_option("literal")
            # The inspector redraws after a mode switch.
            page.locator("#inspect details").filter(has=page.get_by_label("text",exact=True)).first.locator("summary").first.click()
            page.get_by_label("text",exact=True).fill("typed example")
            page.get_by_label("text",exact=True).press("Tab")
            node_id = page.locator(".drawflow-node").get_attribute("data-row")
            page.locator("#inspect summary").filter(has_text="Done →").click()
            page.get_by_label("Return activity output").uncheck()
            page.locator("#inspect summary").filter(has_text="Done →").click()
            page.get_by_label("Return mode").select_option("require")

            def open_done():
                page.locator("#inspect details:not([open]) > summary").filter(
                    has_text="Done →"
                ).click()

            open_done()
            page.get_by_label("Return object", exact=True).select_option(node_id)
            open_done()
            page.get_by_label("Return property", exact=True).select_option("result")
            page.get_by_role("button", name="Add failure route").click()
            page.locator("#inspect summary").filter(has_text="Failed →").click()
            page.get_by_label("Destination").last.select_option("$finish")
            page.locator("#inspect summary").filter(has_text="Failed →").click()
            page.get_by_label("Return activity output").last.uncheck()
            page.locator("#inspect summary").filter(has_text="Failed →").click()
            page.get_by_label("Return binding").select_option("failure."+node_id+".message")
            page.get_by_role("button", name="Publish", exact=True).click()
            expect(page.locator("#feedback")).to_contain_text("Published")
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option("typed-tool-call")
            page.get_by_role("button", name="New session").click()
            page.get_by_role("button", name="Start workflow").click()
            expect(page.locator(".turn").last).to_contain_text("TYPED EXAMPLE",timeout=15000)
            assert not errors, errors
            print("Browser tool authoring, package import, typed inputs and governed test executions passed.")
            return

        create("request-review", "Request review", "Human approval")
        expect(page.locator(".drawflow-node")).to_have_count(2)
        if args.module:
            page.get_by_role(
                "button", name="Qualification.CheckManifest", exact=True
            ).click()
            expect(page.get_by_label("maximumBytes")).to_have_attribute(
                "type", "number"
            )
            page.get_by_label("maximumBytes").fill("20")
            page.get_by_label("allowEmpty").check()
            page.get_by_role("button", name="Save draft").click()
            expect(page.locator("#feedback")).to_contain_text("Draft saved")
            print("Independent module controls passed")
            return
        page.get_by_role("button", name="Condition", exact=True).click()
        page.get_by_label("Activity title").fill("Check request")
        page.get_by_label("Prompt or value").fill("{{input}}")
        page.get_by_label("operand", exact=True).fill("Ship")
        page.locator("summary").filter(has_text="true →").click()
        page.get_by_label("Destination").first.select_option(label="Review request")
        page.locator(".drawflow-node").filter(has_text="Entry · Text input").click()
        page.locator("summary").filter(has_text="done →").click()
        source = (
            page.locator(".drawflow-node")
            .filter(has_text="Entry · Text input")
            .locator(".output")
            .first.bounding_box()
        )
        target = (
            page.locator(".drawflow-node")
            .filter(has_text="Check request")
            .locator(".input")
            .first.bounding_box()
        )
        page.mouse.move(
            source["x"] + source["width"] / 2, source["y"] + source["height"] / 2
        )
        page.mouse.down()
        page.mouse.move(
            target["x"] + target["width"] / 2,
            target["y"] + target["height"] / 2,
            steps=10,
        )
        page.mouse.up()
        page.locator(".drawflow-node").filter(has_text="Entry · Text input").click()
        expect(
            page.locator("#inspect summary").filter(has_text="done → Check request")
        ).to_be_visible()
        # Hold the save request until Validate has been clicked, even on a fast host.
        pending_saves = []
        page.route("**/editor/save", lambda route: pending_saves.append(route))
        with page.expect_request("**/editor/save"):
            page.get_by_role("button", name="Save draft").click()
        page.get_by_role("button", name="Validate", exact=True).click()
        assert len(pending_saves) == 1
        pending_saves[0].continue_()
        page.unroute("**/editor/save")
        expect(page.locator("#feedback")).to_contain_text("Validated")
        # Canvas movement is presentation-only; saving again keeps revision 2.
        node = page.locator(".drawflow-node").first.bounding_box()
        page.mouse.move(node["x"] + 40, node["y"] + 20)
        page.mouse.down()
        page.mouse.move(node["x"] + 55, node["y"] + 40, steps=6)
        page.mouse.up()
        page.get_by_role("button", name="Validate", exact=True).click()
        expect(page.locator("#feedback")).to_contain_text("revision 2")
        metrics("Authoring")
        if args.screenshots:
            args.screenshots.mkdir(parents=True, exist_ok=True)
            page.get_by_label("Appearance").select_option("dark")
            page.screenshot(path=args.screenshots / "workflow-editor.png", animations="disabled")
            page.get_by_label("Appearance").select_option("light")
        page.get_by_role("button", name="Publish", exact=True).click()
        expect(page.locator("#feedback")).to_contain_text("Published")
        page.get_by_role("link", name="Sessions", exact=True).click()
        page.get_by_label("Published workflow").select_option("request-review")
        page.get_by_role("button", name="New session").click()
        page.get_by_label("What needs approval?").fill("Ship")
        page.get_by_role("button", name="Send message").click()
        page.get_by_role("button", name="approve", exact=True).wait_for(timeout=15000)
        metrics("Monitoring")
        session_url = page.url
        page.get_by_role("button", name="approve", exact=True).click()
        expect(page).to_have_url(session_url)
        expect(page.locator("#snapshot")).to_contain_text("completed", timeout=15000)
        page.get_by_role("link", name="Executions", exact=True).click()
        page.locator("a.listrow").filter(has_text="request-review").first.click()
        expect(page.locator("#snapshot")).to_contain_text("completed", timeout=15000)
        if args.without_topology:
            expect(page.locator("#snapshot")).to_contain_text(
                "does not advertise pinned topology"
            )
        else:
            expect(page.locator(".drawflow-node")).to_have_count(3)
            expect(page.locator(".activity-state").first).to_contain_text("Completed")
        if args.screenshots:
            page.evaluate("window.scrollTo(0, 0)")
            page.screenshot(path=args.screenshots / "execution.png", animations="disabled")

        # Stale tabs retain their changes when the server rejects a stale revision.
        editor_url = page.url.split("/executions")[0] + "/workflows?id=request-review"
        older = page.context.new_page()
        older.goto(editor_url)
        newer = page.context.new_page()
        newer.goto(editor_url)
        newer.get_by_label("Workflow title").fill("Request review, updated")
        newer.get_by_role("button", name="Save draft").click()
        expect(newer.locator("#feedback")).to_contain_text("Draft saved")
        older.get_by_label("Workflow title").fill("Competing revision")
        older.get_by_role("button", name="Save draft").click()
        expect(older.locator("#feedback")).to_contain_text("workflow changed")
        expect(older.get_by_label("Workflow title")).to_have_value("Competing revision")
        supports_types = newer.get_by_role("button", name="Types", exact=True).count() > 0
        older.close()
        newer.close()

        def library():
            page.get_by_role("link", name="Workflows", exact=True).click()

        def publish():
            page.get_by_role("button", name="Publish", exact=True).click()
            expect(page.locator("#feedback")).to_contain_text("Published")

        if supports_types:
            page.goto(editor_url.split("/workflows")[0] + "/resources?type=type")
            admin = page.locator("[data-type-admin]")
            admin.get_by_label("Type identifier", exact=True).fill("BrowserDecision")
            admin.get_by_label("Description", exact=True).fill("Browser qualification")
            admin.get_by_label("Property name", exact=True).fill("accepted")
            admin.get_by_role("button", name="Add property").click()
            admin.locator("summary").filter(has_text="accepted").click()
            admin.get_by_label("Property type", exact=True).select_option("boolean")
            admin.locator("summary").filter(has_text="accepted").click()
            admin.get_by_label("Required", exact=True).check()
            admin.get_by_role("button", name="Register revision").click()
            expect(admin.get_by_label("Edit revision")).to_contain_text("BrowserDecision@1")
            admin.get_by_label("Edit revision").select_option("BrowserDecision@1")
            admin.get_by_role("button", name="Inspect dependencies").click()
            expect(admin).to_contain_text("No registered dependencies")
            library()
            create("browser-counter", "Typed retry counter", "Typed counter")
            page.locator(".drawflow-node").filter(has_text="Increment retry count").click()
            expect(page.get_by_label("Operand", exact=True)).to_have_value("1")
            page.get_by_label("Operand", exact=True).fill("2")
            publish()
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option("browser-counter")
            page.get_by_role("button", name="New session").click()
            page.get_by_role("button", name="Start workflow").click()
            expect(page.get_by_text("4", exact=True).first).to_be_visible(timeout=15000)

            library()
            create("browser-boundary", "Explicit workflow boundary", "Workflow Input and Return")
            expect(page.locator(".drawflow-node")).to_have_count(2)
            page.get_by_role("button", name="Workflow Input", exact=True).click()
            expect(page.locator(".drawflow-node")).to_have_count(2)
            expect(page.get_by_role("button", name="Remove block", exact=True)).to_have_count(0)
            page.locator(".drawflow-node").filter(has_text="Return").click()
            expect(page.get_by_label("Return value mode", exact=True)).to_have_value("reference")
            page.get_by_role("button", name="Contract", exact=True).click()
            page.locator("#inspect summary").filter(has_text="Done").click()
            page.get_by_label("Outcome label", exact=True).fill("Completed value")
            page.get_by_role("button", name="Add terminal outcome", exact=True).click()
            page.locator("#inspect summary").filter(has_text="New outcome").click()
            page.get_by_label("Outcome label", exact=True).last.fill("Not found")
            expect(page.get_by_label("Outcome type", exact=True).last).to_have_value("null")
            page.locator(".drawflow-node").filter(has_text="Return").click()
            expect(page.get_by_label("Terminal outcome", exact=True)).to_have_value("done")
            expect(page.get_by_label("Terminal outcome", exact=True)).to_contain_text("Completed value")
            publish()
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option("browser-boundary")
            page.get_by_role("button", name="New session").click()
            page.get_by_label("Answer", exact=True).fill("Explicit boundary value")
            page.get_by_role("button", name="Start workflow", exact=True).click()
            expect(page.locator(".turn").last).to_contain_text("Explicit boundary value", timeout=15000)
            print("Explicit Input/Return authoring and execution passed.")

            library()
            create("browser-projected", "Projected callable outcomes", "Workflow Input and Return")
            page.get_by_role("button", name="Inference", exact=True).click()
            page.get_by_label("Provider connection", exact=True).fill("testing")
            page.get_by_label("Provider connection", exact=True).press("Tab")
            page.get_by_label("Model identifier", exact=True).fill("test-chat")
            page.get_by_label("Model identifier", exact=True).press("Tab")
            page.get_by_label("Prompt mode", exact=True).select_option("literal")
            page.get_by_label("Prompt", exact=True).fill("Return this value")
            page.get_by_label("Prompt", exact=True).press("Tab")
            tools=page.get_by_label("Tools and callable revisions", exact=True)
            binding=next(value for value in tools.locator("option").evaluate_all("options => options.map(o => o.value)") if value.startswith("workflow:browser-boundary@"))
            tools.select_option([binding])
            page.get_by_role("button", name="Project callable outcome ports", exact=True).click()
            port_labels=["Response","browser-boundary · Completed value","browser-boundary · Not found"]
            for label in port_labels:
                page.get_by_role("button", name="Add port: "+label, exact=True).click()
            page.get_by_role("button", name="Remove obsolete port: done", exact=True).click()
            for label in port_labels:
                page.locator("#inspect summary").filter(has_text=label+" →").click()
                page.get_by_label("Destination", exact=True).filter(visible=True).select_option(label="Return")
            page.locator(".drawflow-node").filter(has_text="Workflow Input").click()
            page.locator("#inspect summary").filter(has_text="done →").click()
            page.get_by_label("Destination", exact=True).select_option(label="Inference")
            publish()
            print("Projected callable outcome ports authored and published through the inspector.")

            library()
            create("browser-parallel-join", "Explicit parallel questions", "Parallel questions")
            expect(page.locator(".drawflow-node")).to_have_count(6)
            page.locator(".drawflow-node").filter(has_text="Join").click()
            expect(page.locator("#inspect")).to_contain_text("Waits for every expected parallel execution path")
            publish()
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option("browser-parallel-join")
            page.get_by_role("button", name="New session").click()
            page.get_by_label("Answer", exact=True).fill("Start both branches")
            page.get_by_role("button", name="Start workflow", exact=True).click()
            expect(page.locator(".requests article")).to_have_count(2,timeout=15000)
            for title,answer in [("Left answer","Tests passed"),("Right answer","Review complete")]:
                question=page.locator(".requests article").filter(has=page.get_by_role("heading",name=title,exact=True))
                question.get_by_label("Answer",exact=True).fill(answer)
                question.get_by_role("button",name="Submit answer",exact=True).click()
                if title=="Left answer":expect(page.locator(".requests article")).to_have_count(1,timeout=15000)
            expect(page.locator(".turn").last).to_contain_text("Left: Tests passed; right: Review complete",timeout=15000)
            print("Explicit Parallel/Join template published and executed through both human branches.")

            library()
            create("browser-construction", "Ordered typed inputs", "Workflow Input and Return")
            page.get_by_role("button", name="Construct Array", exact=True).click()
            page.locator("#inspect summary").filter(has_text="Items").click()
            page.get_by_label("Item type",exact=True).select_option("integer")
            page.get_by_role("button",name="Add input",exact=True).click()
            page.locator("#inspect summary").filter(has_text="Input 1").click()
            page.get_by_label("Item",exact=True).fill("42")
            page.get_by_label("Item",exact=True).press("Tab")
            page.get_by_role("button",name="Add input",exact=True).click()
            array_id=page.locator(".drawflow-node").filter(has_text="Construct Array").get_attribute("data-row")
            page.get_by_role("button",name="Format text",exact=True).click()
            page.get_by_label("Value",exact=True).fill("Values: {{ports."+array_id+".done}}")
            page.get_by_label("Value",exact=True).press("Tab")
            format_id=page.locator(".drawflow-node").filter(has_text="Format text").get_attribute("data-row")
            for source,target in [("Workflow Input","Construct Array"),("Construct Array","Format text"),("Format text","Return")]:
                page.locator(".drawflow-node").filter(has_text=source).click()
                page.locator("#inspect summary").filter(has_text="done →").click()
                page.get_by_label("Destination",exact=True).select_option(label=target)
            page.locator(".drawflow-node").filter(has_text="Return").click()
            page.get_by_label("Return value binding",exact=True).select_option("ports."+format_id+".done")
            page.get_by_label("Canvas relationships",exact=True).select_option("data")
            expect(page.locator(".relationships.data .drawflow-node")).to_have_count(4)
            expect(page.locator(".relationships.data .connection")).to_have_count(1)
            expect(page.locator('[data-row="'+format_id+'"] .output')).to_have_attribute("data-port","ports."+format_id+".done")
            page.get_by_label("Canvas relationships",exact=True).select_option("execution")
            page.get_by_role("button",name="Cancel",exact=True).click()
            cancel_id=page.locator(".drawflow-node").filter(has_text="Cancel").get_attribute("data-row")
            page.get_by_label("Canvas relationships",exact=True).select_option("cancellation")
            expect(page.locator(".relationships.cancellation .drawflow-node")).to_have_count(5)
            source=page.locator('[data-row="'+cancel_id+'"] .output').bounding_box()
            target=page.locator('[data-row="'+format_id+'"] .input').bounding_box()
            page.mouse.move(source["x"]+source["width"]/2,source["y"]+source["height"]/2)
            page.mouse.down()
            page.mouse.move(target["x"]+target["width"]/2,target["y"]+target["height"]/2,steps=12)
            page.mouse.up()
            page.locator('[data-row="'+format_id+'"]').click()
            expect(page.get_by_label("Cancellation subscriptions",exact=True)).to_have_values([cancel_id])
            page.get_by_label("Cancellation subscriptions",exact=True).select_option([])
            page.get_by_label("Canvas relationships",exact=True).select_option("execution")
            page.locator('[data-row="'+cancel_id+'"]').click()
            page.locator("#inspect summary").filter(has_text="Block actions").click()
            page.once("dialog",lambda dialog: dialog.accept())
            page.get_by_role("button",name="Remove block",exact=True).click()
            publish()
            print("Data relationships and graphical cancellation subscriptions share inspector configuration.")
            page.get_by_role("link",name="Sessions",exact=True).click()
            page.get_by_label("Published workflow").select_option("browser-construction")
            page.get_by_role("button",name="New session").click()
            page.get_by_label("Answer",exact=True).fill("Construct")
            page.get_by_role("button",name="Start workflow",exact=True).click()
            expect(page.locator(".turn").last).to_contain_text("Values: [42,0]",timeout=15000)
            print("Array construction and text formatting authored and executed without JSON editing.")
            library()
            create("typed-choice-options", "Independent option values", "Typed workflow")
            page.get_by_role("button", name="Choice", exact=True).click()
            choice_id = page.locator(".drawflow-node").get_attribute("data-row")

            def option_box(label):
                return page.locator("#inspect details").filter(
                    has=page.locator("summary").filter(has_text=label + " →")
                ).first

            option_box("Option A").locator("summary").first.click()
            option_box("Option A").get_by_label("Option type", exact=True).select_option("integer")
            option_box("Option A").locator("summary").first.click()
            option_box("Option A").get_by_label("Option value", exact=True).fill("42")
            option_box("Option A").get_by_label("Option value", exact=True).press("Tab")
            option_box("Option A").get_by_label("Outcome name", exact=True).fill("Count")
            option_box("Option A").get_by_label("Outcome name", exact=True).press("Tab")
            option_box("Option B").locator("summary").first.click()
            option_box("Option B").get_by_label("Option type", exact=True).select_option("null")
            option_box("Option B").locator("summary").first.click()
            option_box("Option B").get_by_role("button", name="Initialise option value for selected type").click()
            page.get_by_role("button", name="Save draft", exact=True).click()
            expect(page.locator("#feedback")).to_contain_text("Draft saved")
            page.reload()
            page.locator(".drawflow-node").click()
            assert page.locator(".drawflow-node").get_attribute("data-row") == choice_id
            option_box("Count").locator("summary").first.click()
            expect(option_box("Count").get_by_label("Option type", exact=True)).to_have_value("integer")
            expect(option_box("Count").get_by_label("Option value", exact=True)).to_have_value("42")
            option_box("Option B").locator("summary").first.click()
            expect(option_box("Option B").get_by_label("Option type", exact=True)).to_have_value("null")
            page.get_by_role("button", name="Validate", exact=True).click()
            expect(page.locator("#feedback")).to_contain_text("incompatible")
            print("Typed Choice option controls preserve IDs and values and report incompatible terminal contracts.")

            library()
            create(
                "dynamic-editor", "Configure a model and a question", "Typed workflow"
            )
            page.get_by_role("button", name="Inference", exact=True).click()
            page.get_by_label("Provider connection", exact=True).fill("testing")
            page.get_by_label("Provider connection", exact=True).press("Tab")

            def open_settings():
                page.locator("details:not([open]) > summary").filter(
                    has_text="Dynamic inference settings"
                ).click()

            open_settings()
            page.get_by_role("button", name="Bind model", exact=True).click()
            open_settings()
            page.get_by_label("model mode", exact=True).select_option("literal")
            open_settings()
            page.get_by_label("model", exact=True).fill("test-chat")
            page.get_by_label("model", exact=True).press("Tab")
            page.get_by_label("Prompt mode", exact=True).select_option("literal")
            page.get_by_label("Prompt", exact=True).fill("Produce a proposal")
            page.get_by_label("Prompt", exact=True).press("Tab")
            inference_id = page.locator(".drawflow-node").get_attribute("data-row")
            page.get_by_role("button", name="Confirmation", exact=True).click()
            page.get_by_label("Question", exact=True).fill("Approve the proposal? ")
            page.get_by_label("Question", exact=True).press("Tab")
            page.locator(".drawflow-node").filter(has_text="Inference").click()
            page.locator("#inspect summary").filter(has_text="done →").click()
            page.get_by_label("Destination").select_option(label="Confirmation")
            page.locator(".drawflow-node").filter(has_text="Confirmation").click()
            page.get_by_label("Question reference", exact=True).select_option(
                inference_id
            )
            assert (
                "{{" + inference_id + "}}"
                in page.get_by_label("Question", exact=True).input_value()
            )
            for outcome in ("approve", "reject"):

                def route_box():
                    return page.locator("#inspect details").filter(
                        has=page.locator("summary").filter(has_text=outcome + " →")
                    )

                route_box().locator("summary").first.click()
                route_box().get_by_label("Return activity output").uncheck()
                route_box().locator("summary").first.click()
                route_box().get_by_label("Return binding").select_option(inference_id)
            publish()
            print(
                "Published dynamic model configuration and a confirmation template in Chromium."
            )

        # A runner's choice may lead to an operator confirmation in the same session.
        library()
        create("choice-confirm", "Choice then confirmation", "Human approval")
        page.get_by_role("button", name="Choice", exact=True).click()
        page.get_by_label("Prompt or value").fill("Which option for ")
        coalesce = page.get_by_role("button", name="Coalesce", exact=True)
        supports_combine = not (args.without_topology or args.without_model_prompts)
        if supports_combine:
            coalesce.click()
            entry_id = page.locator(".drawflow-node").filter(has_text="Entry · Text input").get_attribute("data-row")
            page.get_by_label("Insert binding").select_option("{{" + entry_id + ".result}}")
            page.get_by_label("Combined output").press("End")
            page.get_by_label("Combined output").press_sequentially(" / ")
            page.locator("summary").filter(has_text="done →").click()
            page.get_by_label("Destination").select_option(label="Choice")
        page.get_by_role("button", name="Variables", exact=True).click()
        page.get_by_label("New variable name").fill("counter")
        session_scope = page.get_by_label("Scope", exact=True)
        if supports_combine:
            session_scope.select_option("session")
        counter_binding = "{{vars.session.counter}}" if supports_combine else "{{vars.counter}}"
        page.get_by_label("Initial value").fill("5")
        page.get_by_role("button", name="Add variable").click()
        expect(page.get_by_label("Variable name", exact=True)).to_have_value("counter")
        page.get_by_role("button", name="Variables", exact=True).click()
        page.locator("#inspect summary").filter(has_text="counter").click()
        page.get_by_role("button", name="Add increment block").click()
        expect(page.get_by_label("Amount to add")).to_have_value("1")
        if supports_combine:
            expect(page.get_by_label("Scope", exact=True)).to_have_value("session")
        page.locator("summary").filter(has_text="done →").click()
        page.get_by_label("Destination").select_option(label="Coalesce" if supports_combine else "Choice")
        page.get_by_role("button", name="Variables", exact=True).click()
        page.locator("#inspect summary").filter(has_text="counter").click()
        page.get_by_role("button", name="Edit Set counter").click()
        page.locator("summary").filter(has_text="done →").click()
        page.get_by_label("Destination").select_option(label="Increment counter")
        page.locator(".drawflow-node").filter(has_text="Choice").filter(has_text="Option A").click()
        if supports_combine:
            page.locator(".drawflow-node").filter(has_text="Coalesce").click()
            page.get_by_label("Insert binding").select_option(counter_binding)
            page.locator(".drawflow-node").filter(has_text="Choice").filter(has_text="Option A").click()
        page.get_by_label("Insert binding").select_option("{{input}}" if supports_combine else "{{vars.counter}}")
        page.locator("summary").filter(has_text="Option A →").click()
        page.get_by_label("Destination").first.select_option(label="Review request")
        page.locator(".drawflow-node").filter(has_text="Entry · Text input").click()
        page.locator("summary").filter(has_text="done →").click()
        page.get_by_label("Destination").select_option(label="Set counter")
        publish()
        page.goto(page.url.split("/operator/")[0] + "/runner/sessions")
        page.get_by_label("Published workflow").select_option("choice-confirm")
        page.get_by_role("button", name="New session").click()
        page.get_by_label("What needs approval?").fill("Ship")
        page.get_by_role("button", name="Send message").click()
        expect(page.locator("#snapshot")).to_contain_text("Which option for Ship / 6" if supports_combine else "Which option for 6", timeout=15000)
        choice = page.get_by_role("button", name="Option A", exact=True)
        expect(choice).to_be_visible(timeout=15000)
        runner_session = page.url
        choice.click()
        confirm = page.get_by_role("button", name="approve", exact=True)
        expect(confirm).to_be_visible(timeout=15000)
        expect(page).to_have_url(runner_session)
        confirm.click()
        expect(page.locator("#snapshot")).to_contain_text("completed", timeout=15000)
        expect(page).to_have_url(runner_session)
        page.goto(editor_url)

        library()
        create("review-child", "Review child", "Callable workflow")
        page.get_by_role("button", name="Contract", exact=True).click()
        page.get_by_label("Type", exact=True).first.select_option("object")
        page.get_by_label("New field name").fill("request")
        page.get_by_role("button", name="Add field", exact=True).click()
        expect(
            page.locator("#inspect summary").filter(has_text="request")
        ).to_be_visible()

        page.get_by_role("button", name="Text input", exact=True).click()
        page.get_by_label("Activity title", exact=True).fill("Reviewer")
        page.get_by_label("Prompt or value").fill("Enter the review")
        page.locator(".drawflow-node").filter(has_text="Entry · Text input").click()
        page.locator("summary").filter(has_text="done →").click()
        page.get_by_label("Destination").select_option(label="Reviewer")
        publish()
        if supports_types:
            library()
            create("second-review", "Second review", "Callable workflow")
            page.get_by_role("button", name="Contract", exact=True).click()
            page.get_by_label("Type", exact=True).first.select_option("object")
            page.get_by_label("New field name").fill("collection")
            page.get_by_role("button", name="Add field", exact=True).click()
            publish()
            library()
            create("multi-review-editor", "Multiple governed tools", "Typed workflow")
            page.get_by_role("button", name="Variables", exact=True).click()
            page.get_by_label("New variable name").fill("policy")
            page.get_by_label("New variable type").select_option("string")
            page.get_by_role("button", name="Add variable", exact=True).click()
            page.locator("summary").filter(has_text="policy · run").click()
            page.get_by_label("Scope", exact=True).select_option("session")
            page.locator("summary").filter(has_text="policy · session").click()
            page.get_by_label("Initialise", exact=True).check()
            page.get_by_role("button", name="Agent", exact=True).click()
            tools = page.get_by_label("Tools and callable revisions")
            keys = [tools.locator("option").filter(has_text="workflow:" + name + "@").get_attribute("value")
                    for name in ("review-child", "second-review")]
            tools.select_option(keys)
            for tool, key in [("review-child", "request"), ("second-review", "collection")]:
                title = page.locator("summary").filter(has_text=tool + " · argument ownership")
                title.click()
                page.get_by_label("Workflow supplies " + key).check()
                title.click()
                page.get_by_label(key + " binding").select_option("vars.session.policy")
            page.get_by_role("button", name="Save draft", exact=True).click()
            expect(page.locator("#feedback")).to_contain_text("Draft saved")
            page.reload()
            page.locator(".drawflow-node").filter(has_text="Agent").click()
            for tool, key in [("review-child", "request"), ("second-review", "collection")]:
                page.locator("summary").filter(has_text=tool + " · argument ownership").click()
                expect(page.get_by_label(key + " binding")).to_have_value("vars.session.policy")
            library()
            create("infer-contract-editor", "Check Inference output", "Typed workflow")
            page.get_by_role("button", name="Inference", exact=True).click()
            page.get_by_label("Tools and callable revisions").select_option(keys[0])
            page.get_by_label("Structured response", exact=True).check()
            page.get_by_role("button", name="Validate", exact=True).click()
            expect(page.locator("#feedback")).to_contain_text("incompatible with the Inference")
        library()
        create("review-parent", "Parent review", "Callable workflow")
        page.get_by_role("button", name="Contract", exact=True).click()
        page.get_by_label("Expose as callable workflow").uncheck()
        page.get_by_role("button", name="Call workflow", exact=True).click()
        page.get_by_label("Prompt or value").fill("{{input}}")
        tools = page.get_by_label("Tools and callable revisions")
        binding = (
            tools.locator("option")
            .filter(has_text="workflow:review-child@")
            .get_attribute("value")
        )
        tools.select_option(binding)
        page.locator(".drawflow-node").filter(has_text="Entry · Text input").click()
        page.locator("summary").filter(has_text="done →").click()
        page.get_by_label("Destination").select_option(label="Call workflow")
        publish()

        def start_session(workflow, prompt):
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option(workflow)
            page.get_by_role("button", name="New session").click()
            page.locator('textarea[name="prompt"]').fill(prompt)
            page.get_by_role("button", name="Send message").click()

        start_session("review-parent", json.dumps({"request": "Draft"}))
        page.get_by_label("Answer", exact=True).wait_for(timeout=15000)
        page.get_by_role("link", name="Execution details", exact=False).click()
        page.get_by_role("link", name="Child ·", exact=False).click()
        expect(page.locator("#snapshot h2").first).to_have_text("review-child")
        # Simulate process loss while the child is at a durable input gate.
        server.kill()
        server.wait(timeout=15)
        server = launch(
            stack, [args.server.resolve()], env=env, cwd=root, stdout=log, stderr=log
        )
        for _ in range(200):
            try:
                urlopen(endpoint + "/health/ready", timeout=0.3).close()
                break
            except OSError:
                time.sleep(0.05)
        page.get_by_label("Answer", exact=True).fill("Approved after restart")
        child_url = page.url
        page.get_by_role("button", name="Submit answer").click()
        expect(page).to_have_url(child_url)
        expect(page.locator("#snapshot")).to_contain_text("completed", timeout=15000)
        page.get_by_role("link", name="Executions", exact=True).click()
        page.locator("a.listrow").filter(has_text="review-parent").first.click()
        expect(page.locator("#snapshot")).to_contain_text(
            "Approved after restart", timeout=15000
        )
        library()
        create("chat-test", "Test conversation", "Conversational agent")
        page.locator(".drawflow-node").filter(has_text="Assistant").click()
        page.get_by_role("button", name="Discover models").click()
        expect(page.locator("#inspect")).to_contain_text("test-chat")
        publish()
        # Use runner authority for the conversation.
        page.get_by_role("link", name="Connections", exact=True).click()
        page.get_by_role("button", name="Open workspace").click()
        start_session("chat-test", "Hello")
        expect(page.locator(".markdown")).to_contain_text(
            "Recorded reply", timeout=15000
        )
        page.get_by_role("link", name="Execution details", exact=False).last.click()
        if not (args.without_topology or args.without_model_prompts):
            page.get_by_role("link", name="View prompt").last.click()
            expect(page.locator("#model-prompt pre").last).to_have_text("Hello")
            page.locator("details[data-block]").last.locator("summary").click()
            expect(page.locator("details[data-block]").last).to_contain_text("Resolved input")
        proc.terminate()
        proc.wait(timeout=15)
        proc = launch(
            stack,
            [args.web.resolve(), "--no-browser", "--port", "0"],
            env=client_env,
            stdout=subprocess.PIPE,
            text=True,
        )
        proc.stdout.readline()
        proc.stdout.readline()
        page.goto(proc.stdout.readline().strip())
        page.get_by_role("link", name="Sessions", exact=True).click()
        page.get_by_role("link", name="chat-test", exact=True).click()
        expect(page.locator(".markdown")).to_contain_text("Recorded reply")
        # A separately installed local runner can be discovered without copying tokens.
        previous = page.url
        second_port = free_port()
        local_token = secrets.token_hex(32)
        localenv = dict(
            env,
            XIN_STATE=str(root / "second-state"),
            XIN_WORKFLOWS=str(root / "second-workflows"),
            XIN_PORT=str(second_port),
            XIN_RUNNER_TOKEN=local_token,
            XIN_OPERATOR_TOKEN=secrets.token_hex(32),
        )
        launch(
            stack,
            [args.server.resolve()],
            env=localenv,
            cwd=root,
            stdout=log,
            stderr=log,
        )
        local = root / "config" / "xin-agent"
        local.mkdir(mode=0o700)
        (local / "config.toml").write_text(
            f"schema_version=1\n[server]\nport={second_port}\n"
        )
        (local / "runner.token").write_text(local_token)
        for file in local.iterdir():
            file.chmod(0o600)
        for _ in range(200):
            try:
                urlopen(
                    f"http://127.0.0.1:{second_port}/health/ready", timeout=0.3
                ).close()
                break
            except OSError:
                time.sleep(0.05)
        page.get_by_role("link", name="Connections", exact=True).click()
        page.get_by_role("button", name="Use local workstation").click()
        expect(page.locator(".server-link")).to_contain_text("Local workstation · runner")
        page.goto(previous)
        expect(page.get_by_role("alert")).to_contain_text("server selection changed")
        expect(page.locator("body")).not_to_contain_text("Recorded reply")
        page.get_by_role("link", name="Connections", exact=True).click()
        page.locator(".item").filter(has_text="Development workstation").get_by_role(
            "button", name="Open workspace"
        ).click()
        page.goto(previous)
        expect(page.locator(".markdown")).to_contain_text("Recorded reply")
        assert not errors, errors
        assert runner not in page.content() and operator not in page.content()
        print("Author, validate, publish, submit, approve and inspect passed")


if __name__ == "__main__":
    main()
