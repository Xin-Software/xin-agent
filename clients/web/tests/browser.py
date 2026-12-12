# /// script
# dependencies = ["playwright==1.59.0"]
# ///
"""Browser qualification using supplied independent production executables."""

import re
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
    parser.add_argument("--functional", action="store_true")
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

        if args.functional:
            from functional_browser import exercise
            exercise(page, create, expect)
            assert not errors, errors
            return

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
                text_box=page.locator("details").filter(has=page.get_by_label("text",exact=True)).last
                if text_box.get_attribute("open") is None:text_box.locator("summary").first.click()
                page.get_by_label("text", exact=True).fill("hello world")
                page.get_by_label("text", exact=True).press("Tab")
                page.get_by_role("button", name="Run tool test").click()
                turn = page.locator(".turn").last
                expect(turn).to_contain_text(expected, timeout=15000)
                page.goto(resources_url)
            card = page.locator("article").filter(has=page.get_by_role("heading", name="calculate_statistics"))
            card.get_by_role("button", name="Prepare tool test").click()
            for i,value in enumerate(("2","3","10"),1):
                values=page.locator('details').filter(has=page.locator('summary').filter(has_text='values')).first
                if values.get_attribute("open") is None:values.locator('summary').first.click()
                page.get_by_role('button',name='Add item',exact=True).click()
                values=page.locator('details').filter(has=page.locator('summary').filter(has_text='values')).first
                if values.get_attribute("open") is None:values.locator('summary').first.click()
                item=page.locator('details').filter(has=page.locator('summary').filter(has_text='values '+str(i))).last
                if item.get_attribute("open") is None:item.locator('summary').first.click()
                item.get_by_label('Item',exact=True).fill(value)
                item.get_by_label('Item',exact=True).press('Tab')
            if args.screenshots:
                args.screenshots.mkdir(parents=True, exist_ok=True)
                page.screenshot(path=args.screenshots / "registered-tool.png", animations="disabled")
            page.get_by_role("button", name="Run tool test").click()
            expect(page.locator(".turn").last).to_contain_text("median", timeout=15000)
            page.get_by_role("navigation",name="Workspace").get_by_role("link", name="Workflows", exact=True).click()
            from typed_tool_browser import exercise
            exercise(page,create,expect)
            assert not errors, errors
            print("Browser tool authoring, package import, typed inputs and governed test executions passed.")
            return

        create("request-review", "Request review", "Human approval")
        expect(page.locator(".drawflow-node")).to_have_count(5)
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
        page.get_by_role("button",name="Format text",exact=True).click()
        page.get_by_label("Value",exact=True).fill("Review {{input}}")
        page.get_by_label("Value",exact=True).press("Tab")
        page.locator("#inspect summary").filter(has_text="done →").click()
        page.get_by_label("Destination",exact=True).select_option(label="Confirmation")
        entry_node=page.locator(".drawflow-node").filter(has=page.get_by_text("Workflow Input",exact=True))
        format_node=page.locator(".drawflow-node").filter(has=page.get_by_text("Format text",exact=True))
        source=entry_node.locator(".output").first.bounding_box()
        target=format_node.locator(".input").first.bounding_box()
        page.mouse.move(source["x"]+source["width"]/2,source["y"]+source["height"]/2)
        page.mouse.down()
        page.mouse.move(target["x"]+target["width"]/2,target["y"]+target["height"]/2,steps=10)
        page.mouse.up()
        entry_node.click()
        expect(page.locator("#inspect summary").filter(has_text="done → Format text")).to_be_visible()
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
        page.get_by_label("Answer",exact=True).fill("Ship")
        page.get_by_role("button", name="Start workflow",exact=True).click()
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
            expect(page.locator(".drawflow-node")).to_have_count(6)
            expect(page.locator(".activity-state").first).to_contain_text("completed")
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
            page.get_by_role("navigation",name="Workspace").get_by_role("link", name="Workflows", exact=True).click()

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
            create("browser-counter", "Typed retry counter", "Counter iteration")
            page.locator(".drawflow-node").filter(has_text="Set variable").nth(1).click()
            expect(page.get_by_label("Operand", exact=True)).to_have_value("1")
            page.get_by_label("Operand", exact=True).fill("2")
            publish()
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option("browser-counter")
            page.get_by_role("button", name="New session").click()
            page.get_by_label("Answer",exact=True).fill("0")
            page.get_by_role("button", name="Start workflow").click()
            expect(page.locator(".turn").last).to_contain_text("2",timeout=15000)

            library()
            create("browser-loop", "Repeated typed counter", "Workflow Input and Return")
            page.get_by_role("button",name="Contract",exact=True).click()
            page.get_by_label("input type",exact=True).select_option("integer")
            page.locator("#inspect summary").filter(has_text="Done").click()
            page.get_by_label("Outcome type",exact=True).select_option("integer")
            entry=page.locator('.drawflow-node').filter(has_text='Workflow Input').get_attribute('data-row')
            page.get_by_role("button",name="Loop",exact=True).click()
            loop=page.locator('.drawflow-node').filter(has_text='Loop').get_attribute('data-row')
            tools=page.get_by_label('Tools and callable revisions',exact=True)
            tools.select_option(tools.locator('option').filter(has_text='workflow:browser-counter@').get_attribute('value'))
            page.get_by_label('Repeat outcome',exact=True).select_option('repeat')
            page.get_by_role('button',name='Add port: Finished',exact=True).click()
            page.locator('#inspect summary').filter(has_text='Finished →').click()
            page.get_by_label('Destination',exact=True).select_option(label='Return')
            page.locator('[data-row="'+entry+'"]').click()
            page.locator('#inspect summary').filter(has_text='done →').click()
            page.get_by_label('Destination',exact=True).select_option(label='Loop')
            page.locator('[data-row="'+loop+'"]').click()
            page.get_by_label('Workflow input mode',exact=True).select_option('reference')
            page.get_by_label('Workflow input binding',exact=True).select_option('ports.'+entry+'.done')
            page.locator('.drawflow-node').filter(has_text='Return').click()
            options=page.get_by_label('Return value binding',exact=True)
            options.select_option(options.locator('option').filter(has_text='ports.'+loop+'.').get_attribute('value'))
            publish()
            page.get_by_role('link',name='Sessions',exact=True).click()
            page.get_by_label('Published workflow').select_option('browser-loop')
            page.get_by_role('button',name='New session').click()
            page.get_by_label('Answer',exact=True).fill('0')
            page.get_by_role('button',name='Start workflow',exact=True).click()
            expect(page.locator('.turn').last).to_contain_text('completed',timeout=15000)
            expect(page.locator('.turn').last.locator('pre')).to_have_text('4')
            print('Native Loop body and parent authored, pinned and executed through graphical controls.')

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
            create("browser-context-manager", "Explicit Context identity", "Workflow Input and Return")
            page.get_by_role("button", name="Contract", exact=True).click()
            page.get_by_label("input type", exact=True).select_option("context")
            page.locator("#inspect summary").filter(has_text="Done").click()
            page.get_by_label("Outcome type", exact=True).select_option("context")
            publish()
            library()
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option("browser-context-manager")
            page.get_by_role("button", name="New session").click()
            expect(page.locator('[name=typedValue]')).to_have_value('{"messages":[]}')
            page.get_by_role("button", name="Start workflow", exact=True).click()
            expect(page.locator(".turn").last).to_contain_text("completed", timeout=15000)
            expect(page.locator(".turn").last.locator("pre")).to_contain_text('"messages": []')
            library()
            create("browser-custom-context", "Explicit model Context", "Workflow Input and Return")
            for kind in ("Managed Inference", "Custom Inference", "Managed Agent", "Custom Agent", "Intelligent Dispatch"):
                expect(page.get_by_role("button", name=kind, exact=True)).to_have_count(1)
            page.get_by_role("button", name="Custom Agent", exact=True).click()
            manager=page.get_by_label("Context management workflow", exact=True)
            selected=next(value for value in manager.locator("option").evaluate_all("options => options.map(o => o.value)") if value.startswith("workflow:browser-context-manager@"))
            manager.select_option(selected)
            expect(page.get_by_label("Context replacement outcome", exact=True)).to_have_value("done")
            expect(page.get_by_label("Instructions", exact=True)).to_have_count(0)
            expect(page.get_by_label("Context management workflow", exact=True)).not_to_contain_text("browser-boundary")
            print("Context contracts, five AI activities and compatible management assignment inspected in Chromium.")

            library()
            create("browser-projected", "Projected callable outcomes", "Workflow Input and Return")
            page.get_by_role("button", name="Intelligent Dispatch", exact=True).click()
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
            port_labels=["browser-boundary · Completed value","browser-boundary · Not found"]
            for label in port_labels:
                page.get_by_role("button", name="Add port: "+label, exact=True).click()
            # Each application outcome has its own continuation. No implicit merge or union.
            for index,label in enumerate(port_labels):
                if index:
                    page.get_by_role("button",name="Return",exact=True).click()
                    page.get_by_label("Activity title",exact=True).fill("Return "+str(index))
                    page.get_by_label("Activity title",exact=True).press("Tab")
                else:page.locator(".drawflow-node").filter(has=page.get_by_text("Return",exact=True)).click()
                page.get_by_label("Terminal outcome",exact=True).select_option("done")
                page.get_by_label("Return value mode",exact=True).select_option("literal")
                page.get_by_label("Return value",exact=True).fill(label)
                page.get_by_label("Return value",exact=True).press("Tab")
                page.locator(".drawflow-node").filter(has=page.get_by_text("Intelligent Dispatch",exact=True)).click()
                box=page.locator("#inspect details").filter(has=page.locator("summary").filter(has_text=label+" →")).first
                if box.get_attribute("open") is None:box.locator("summary").first.click()
                box.get_by_label("Destination",exact=True).select_option(label="Return"+(" "+str(index) if index else ""))
            page.get_by_role("button",name="Return",exact=True).click()
            page.get_by_label("Activity title",exact=True).fill("Propagate")
            page.get_by_label("Activity title",exact=True).press("Tab")
            page.get_by_label("Terminal outcome",exact=True).select_option("")
            page.locator(".drawflow-node").filter(has=page.get_by_text("Intelligent Dispatch",exact=True)).click()
            page.get_by_role("button",name="Add operational continuation",exact=True).click()
            box=page.locator("#inspect details").filter(has=page.locator("summary").filter(has_text="Failure or cancellation →")).first
            if box.get_attribute("open") is None:box.locator("summary").first.click()
            box.get_by_label("Destination",exact=True).select_option(label="Propagate")
            page.locator(".drawflow-node").filter(has_text="Workflow Input").click()
            page.locator("#inspect summary").filter(has_text="done →").click()
            page.get_by_label("Destination",exact=True).select_option(label="Intelligent Dispatch")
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
            create("typed-choice-options", "Independent option values", "Workflow Input and Return")
            page.get_by_role("button", name="Choice", exact=True).click()
            choice_id = page.locator(".drawflow-node").filter(has=page.get_by_text("Choice",exact=True)).get_attribute("data-row")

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
            page.locator('[data-row="'+choice_id+'"]').click()
            assert page.locator('[data-row="'+choice_id+'"]').count()==1
            option_box("Count").locator("summary").first.click()
            expect(option_box("Count").get_by_label("Option type", exact=True)).to_have_value("integer")
            expect(option_box("Count").get_by_label("Option value", exact=True)).to_have_value("42")
            option_box("Option B").locator("summary").first.click()
            expect(option_box("Option B").get_by_label("Option type", exact=True)).to_have_value("null")
            page.get_by_role("button", name="Validate", exact=True).click()
            expect(page.locator("#feedback")).not_to_contain_text("Validated")
            print("Typed Choice option controls preserve IDs and values and report incompatible terminal contracts.")

            library()
            create(
                "dynamic-editor", "Configure a model and a question", "Workflow Input and Return"
            )
            page.get_by_role("button", name="Managed Inference", exact=True).click()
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
            inference_id=page.locator('.drawflow-node').filter(has=page.get_by_text('Managed Inference',exact=True)).get_attribute('data-row')
            def dynamic_node(title):return page.locator('.drawflow-node').filter(has=page.locator('.node-label').filter(has_text=re.compile('^'+re.escape(title)+'$')))
            def dynamic_route(label,target):
                box=page.locator('#inspect details').filter(has=page.locator('summary').filter(has_text=label+' →')).first
                if box.get_attribute('open') is None:box.locator('summary').first.click()
                box.get_by_label('Destination',exact=True).select_option(label=target)
            page.get_by_role('button',name='Confirmation',exact=True).click()
            page.get_by_label('Question mode',exact=True).select_option('template')
            page.get_by_label('Question',exact=True).fill('Approve the proposal? {{ports.'+inference_id+'.done}}')
            page.get_by_label('Question',exact=True).press('Tab')
            page.get_by_role('button',name='Merge',exact=True).click()
            dynamic_route('done','Return')
            dynamic_node('Confirmation').click()
            for outcome in ['approve','reject']:dynamic_route(outcome,'Merge')
            page.get_by_role('button',name='Return',exact=True).click()
            page.get_by_label('Activity title',exact=True).fill('Propagate')
            page.get_by_label('Activity title',exact=True).press('Tab')
            page.get_by_label('Terminal outcome',exact=True).select_option('')
            dynamic_node('Confirmation').click()
            page.get_by_role('button',name='Add operational continuation',exact=True).click()
            dynamic_route('Failure or cancellation','Propagate')
            dynamic_node('Managed Inference').click();dynamic_route('done','Confirmation')
            dynamic_node('Workflow Input').click();dynamic_route('done','Managed Inference')
            dynamic_node('Return').click()
            page.get_by_label('Return value binding',exact=True).select_option('ports.'+inference_id+'.done')
            publish()
            print('Published dynamic model configuration and a typed confirmation template in Chromium.')

        # A runner's choice may lead to an operator confirmation in the same session.
        library()
        def node(title):return page.locator('.drawflow-node').filter(has=page.locator('.node-label').filter(has_text=re.compile('^'+re.escape(title)+'$')))
        def connect_outcome(label,target):
            box=page.locator('#inspect details').filter(has=page.locator('summary').filter(has_text=label+' →')).first
            if box.get_attribute("open") is None:box.locator('summary').first.click()
            box.get_by_label('Destination',exact=True).select_option(label=target)
        def object_input(property_name):
            page.get_by_role('button',name='Contract',exact=True).click()
            page.get_by_label('input type',exact=True).select_option('object')
            page.get_by_label('Property name',exact=True).fill(property_name)
            page.get_by_role('button',name='Add property',exact=True).click()
            box=page.locator('#inspect details').filter(has=page.locator('summary').filter(has_text=property_name)).last
            box.locator('summary').first.click()
            box.get_by_label('Required',exact=True).check()
        create('review-child','Review child','Workflow Input and Return')
        object_input('request')
        page.get_by_role('button',name='Text input',exact=True).click()
        question=node('Text input').get_attribute('data-row')
        page.get_by_label('Activity title',exact=True).fill('Reviewer')
        page.get_by_label('Activity title',exact=True).press('Tab')
        page.get_by_label('Question mode',exact=True).select_option('template')
        page.get_by_label('Question',exact=True).fill('Enter the review for {{input.request}}')
        page.get_by_label('Question',exact=True).press('Tab')
        node('Workflow Input').click();connect_outcome('done','Reviewer')
        node('Reviewer').click();connect_outcome('done','Return')
        node('Return').click();page.get_by_label('Return value binding',exact=True).select_option('ports.'+question+'.done')
        publish()
        if supports_types:
            library()
            create('second-review','Second review','Workflow Input and Return')
            object_input('collection')
            node('Return').click()
            page.get_by_label('Return value mode',exact=True).select_option('literal')
            page.get_by_label('Return value',exact=True).fill('Searched')
            page.get_by_label('Return value',exact=True).press('Tab')
            publish()
            library()
            create("multi-review-editor", "Multiple governed tools", "Workflow Input and Return")
            page.get_by_role("button", name="Variables", exact=True).click()
            page.get_by_label("New variable name").fill("policy")
            page.get_by_label("New variable type").select_option("string")
            page.get_by_role("button", name="Add variable", exact=True).click()
            page.locator("summary").filter(has_text="policy · run").click()
            page.get_by_label("Scope", exact=True).select_option("session")
            page.locator("summary").filter(has_text="policy · session").click()
            page.get_by_label("Initialise", exact=True).check()
            page.get_by_role("button", name="Managed Agent", exact=True).click()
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
            page.locator(".drawflow-node").filter(has_text="Managed Agent").click()
            for tool, key in [("review-child", "request"), ("second-review", "collection")]:
                page.locator("summary").filter(has_text=tool + " · argument ownership").click()
                expect(page.get_by_label(key + " binding")).to_have_value("vars.session.policy")
            library()
            create("infer-contract-editor", "Check Inference output", "Workflow Input and Return")
            page.get_by_role("button", name="Intelligent Dispatch", exact=True).click()
            page.get_by_label("Tools and callable revisions").select_option(keys[0])
            expect(page.get_by_role('button',name='Add port: review-child · Done',exact=True)).to_be_visible()
            # Independent callable results are not forced into the ordinary response contract.
            expect(page.locator('#inspect')).to_contain_text('Callable ports use the pinned revision')
        library()
        create('review-parent','Parent review','Workflow Input and Return')
        entry_id=node('Workflow Input').get_attribute('data-row')
        page.get_by_role('button',name='Call workflow',exact=True).click()
        call_id=node('Call workflow').get_attribute('data-row')
        tools=page.get_by_label('Tools and callable revisions')
        binding=tools.locator('option').filter(has_text='workflow:review-child@').get_attribute('value')
        tools.select_option(binding)
        page.get_by_role('button',name='Add port: Done',exact=True).click()
        page.get_by_role('button',name='Remove obsolete port: done',exact=True).click()
        node('Workflow Input').click();connect_outcome('done','Call workflow')
        node('Call workflow').click();connect_outcome('Done','Return')
        page.get_by_role('button',name='Return',exact=True).click()
        page.get_by_label('Activity title',exact=True).fill('Propagate')
        page.get_by_label('Activity title',exact=True).press('Tab')
        page.get_by_label('Terminal outcome',exact=True).select_option('')
        node('Call workflow').click()
        if page.get_by_role('button',name='Add operational continuation',exact=True).count():page.get_by_role('button',name='Add operational continuation',exact=True).click()
        connect_outcome('Failure or cancellation','Propagate')
        node('Call workflow').click()
        page.get_by_label('Workflow input mode',exact=True).select_option('object')
        box=page.locator('#inspect details').filter(has=page.get_by_label('request mode',exact=True)).last
        if box.get_attribute("open") is None:box.locator('summary').first.click()
        page.get_by_label('request mode',exact=True).select_option('reference')
        box=page.locator('#inspect details').filter(has=page.get_by_label('request binding',exact=True)).last
        if box.get_attribute("open") is None:box.locator('summary').first.click()
        page.get_by_label('request binding',exact=True).select_option('ports.'+entry_id+'.done')
        node('Return').click()
        value=page.get_by_label('Return value binding',exact=True)
        port=value.locator('option').filter(has_text='ports.'+call_id+'.').first.get_attribute('value')
        value.select_option(port)
        publish()

        def start_session(workflow, prompt):
            page.get_by_role("link", name="Sessions", exact=True).click()
            page.get_by_label("Published workflow").select_option(workflow)
            page.get_by_role("button", name="New session").click()
            page.get_by_label('Answer',exact=True).fill(prompt)
            page.get_by_role('button',name='Start workflow',exact=True).click()

        start_session("review-parent", "Draft")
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
        expect(page.locator(".turn").last).to_contain_text("completed", timeout=15000)
        expect(page.locator(".markdown")).to_contain_text("Recorded reply", timeout=15000)
        page.get_by_role("link", name="Execution details", exact=False).last.click()
        if not (args.without_topology or args.without_model_prompts):
            page.get_by_role("link", name="Inspect messages").last.click()
            expect(page.locator("#model-prompt")).to_contain_text("Hello")
            expect(page.locator("#model-prompt")).to_contain_text("Recorded reply")
            page.locator("details[data-block]").last.locator("summary").click()
            page.locator("details[data-block]").last.get_by_role("link", name="Inspect value evidence").click()
            expect(page.locator("#value-evidence")).to_contain_text("available")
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
