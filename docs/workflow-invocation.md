# Callable workflows

Published workflows can opt into invocation. A call creates an ordinary child run with its own Elsa instance, activity state, human requests, workspace and execution evidence. The caller waits on an Elsa bookmark and releases its worker slot. The same call contract powers the **Call workflow** block and workflow tools selected on **Inference** and **Agent** blocks.

## Create a callable workflow

1. Open the workflow editor with **F6**. Create the child, starting with a **Text input** block to receive the caller's input. Connect its last result to **Finish**.
2. Enter the following JSON in **Callable contract** and publish. This example accepts a string, returns a string and delegates no resources. For a child that invokes a model, include the permitted model resource ID in `grants`.
3. In the parent, add **Call workflow**, set its input template (for example `{{message.answer}}`), and select exactly one published binding in **Callable workflow**. Save and publish. For model-selected calls, choose the binding in the **Tools** list on an Agent or Inference block instead.

```json
{"description":"Ask the reviewer for a decision","input":{"type":"string"},"output":{"type":"string"},"grants":[]}
```

The editor stores the exact `workflow:<name>@<version>` binding on the parent. Republishing the child makes its new revision available for selection. Existing parents and sessions retain their pin. Unpublishing the target or removing its callable declaration revokes availability of its authored bindings. The permissions needed to invoke it and to delegate resources to it are separate. The parent's effective scope must include `workflow/<name>`. Each resource listed in the child's contract is intersected with the caller's scope and subject grants.

Contracts accept strings, numbers, booleans, bounded arrays and objects with declared required fields. For example, `{"type":"object","properties":{"approved":"boolean","notes":{"type":"array","items":{"type":"string"}}}}` accepts an approval and up to 64 notes. Blocks exchange text, with structured values encoded as JSON. The service validates both admission input and child output. Model functions expose object properties directly. Scalar and array inputs use a single parameter named `input`. Inference makes one provider request and returns the workflow result for a single proposal, or a JSON array of correlated results for a batch. Agent restores its saved Agent Framework session and supplies each result under the original provider call ID.

## Inspect and operate

Use `execution/children {"runId":"…"}` over RPC or `GET /v1/runs/{id}/children` to list immediate children, their state, binding, occurrence and output. A child ID works with the existing run, trace and cancel APIs. Cancelling a parent also cancels its live descendants. The root interaction queue includes descendant requests, each addressed to its original child visit. `usage/get` and the REST usage endpoint include descendant usage by default; use `inclusive: false` over RPC or `?inclusive=false` over REST for direct usage. Child traces retain the root trace ID.

The default limits are depth 4, 32 total admissions per root, 8 outstanding children per tree and 8 proposals per batch. Configure a JSON file via `XIN_INVOCATION_LIMITS` with the fields `depth`, `total`, `outstanding` and `batch`. Worker capacity still comes from `XIN_EXECUTION_SLOTS`. The service rejects calls exceeding a limit. Waiting releases the worker slot and retains the outstanding-call reservation. Provider calls, tokens, tool calls and activity counts share the root budget.

A native Elsa definition can use `Xin.InvokePinned` with a literal `definitionVersion` containing the full binding or an unambiguous exact version. It shares admission, grants and bookmarks with the editor block.

For existing native definitions, a host can also register callable bindings at startup via `XIN_CALLABLES`. Supply a JSON array. Each entry has `name`, `workflow`, `version` and the same four fields as the authored contract. Use the exact registered definition version. Keep the names unique among tools the same model may see. Public authoring currently exposes awaited calls. The durable edge and immediate admission handles also support later lifecycle extensions.

## Verify

```sh
dotnet build Xin.Agent.slnx
dotnet test tests/Xin.Agent.Tests --no-build
uv run --script tests/workflow_invocation.py
```

The integration test uses temporary service state, one worker slot, a fixture model and real process restarts. It exercises the same human-assisted child through all three entry points, checks the old pin after republication, cancels a tree and runs parallel siblings. It also injects an application-ledger fault between Elsa bookmark persistence and child dispatch.

The delivery fault test kills the process after SQLite commits consumption and before Elsa receives the callback result. The recovered parent is uncertain. The child result and delivery event remain available. A failed child can return a bounded error to an Agent under the original tool call ID. An invalid output contract or uncertain child stops model continuation.
