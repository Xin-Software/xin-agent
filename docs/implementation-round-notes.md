# Implementation Round Notes

Notes gathered while reviewing the workflow authoring interface. These are requirements to consider for a future implementation round, not a specification of completed behavior.

The revised development design is documented in [Typed workflow ports with native Elsa execution](workflow-port-design.md), with verified findings in the [Elsa investigation](elsa-port-investigation.md). The latest review gives Elsa ownership of scheduling and separates execution connections from typed data bindings. It supersedes the earlier proposal for a custom input-readiness scheduler.

## Choice activities should return typed option values

The workflow editor should let authors assign a type and a corresponding literal value to each Choice option. The selected option should produce that typed value on its own output port, while its execution route determines control flow. Give options stable identifiers independent of displayed labels. Bound option values are deferred.

For example, an author could configure options such as `Approve` with Boolean value `true` and `Reject` with Boolean value `false`. Other options should support appropriate values for their declared types, including numbers, strings, enumerations, and structured values where the editor can author them safely.

The current Choice activity uses route labels as the options presented to the user, and its `answer` output is a string containing the selected label. Typed option values should preserve the existing route behavior while making the answer contract explicit and typed. The editor and server should validate each option value against its declared type, and downstream bindings should expose the resulting answer type.

Each option owns its type and value independently. Different options on the same Choice may produce different types through their respective output ports. There is no requirement for one shared answer type across all options.

The prompt remains a string. Its editor should offer operations whose resulting contract is compatible with a string, including applicable references, templates, property operations, fallbacks, and conversions.

## Use one typed workflow model

The authoring and execution model should use typed workflows exclusively. Remove the separate untyped workflow mode so authors do not need to choose between typed and untyped definitions.

The product has not shipped and has no deployed users, so this can be a clean break. Remove untyped-only authoring, validation, and execution paths without implementing migration or historical compatibility for untyped workflows. Recreate the built-in and reference workflow templates using typed workflow definitions.

## Keep inference configuration on Agent and Inference activities

The new-workflow flow should not ask for a provider or model identifier. Configure provider and model selection on the Agent or Inference activities that use them. Remove workflow-level provider and model fields from the creation experience, and ensure the workflow contract and runtime resolve inference settings from the relevant activities.

## Give every workflow a callable input and output contract

Remove the distinction between callable and non-callable workflows. Every workflow should declare a typed input contract and a typed output contract, making every workflow available for invocation wherever workflow invocation is supported.

The contract should use the shared type system. Workflows that produce no result should declare a `null` output, equivalent to a void result. The authoring experience should make input and output contracts available on every workflow, including simple workflows that only need a basic input or no meaningful output.

## Make tool and workflow assignment explicit on Agents

Every callable workflow and tool must be explicitly assigned to an Agent before that Agent can invoke it, subject to resource authority. Make this configuration easy to find in the inspector. The current source includes a “Tools and callable revisions” selector, but the user could not find an assignment option in the interface. Investigate its visibility and usability in the running client.

## Put contracts on input and output ports

Types should belong to the input and output ports of an activity. An activity may expose multiple output ports with different contracts. Each Choice option should be represented by its own typed output port. Validate connections against the destination input contract and make each output available only on execution paths where it was produced.

Each destination input port has an explicitly declared type. Every incoming connection must independently satisfy that contract. Joining paths must not infer a broader destination type or automatically introduce a union. A String output cannot connect to an Integer input. Authors must explicitly convert an incompatible value before connecting it, or connect it to a different input with a compatible contract. Enforce this in both the graphical editor and server validation.

Use output ports to represent successful results and handled failures. An activity can emit the requested object directly on one port and a Failure value containing error information on another. A null-valued output represents completion without a payload; the later review rejects a special Success type. Authors should not be required to wrap ordinary values in Result objects or unpack success values to consume them.

Define how workflow boundaries expose these output ports, how callers select the resulting route, and how Agent tool invocations represent the selected outcome. Preserve the distinction between an application failure value and execution faults, cancellation, or uncertain side effects.

Reject concurrent contributions to a scalar input and require explicit aggregation. Mutually exclusive paths may supply the same compatible input. Consider Workflow Input and Return activities and require exactly one terminal workflow outcome per invocation.

## Explicit conversions and text construction

Provide activities for explicit type conversions, including Integer to String, so authors can compose activities with different port contracts while retaining strict connection validation.

Review and reshape the existing Coalesce activity. The proposed replacement should accept inputs of different types and produce a String. Choose a name that communicates text construction, such as Format text. Authors should be able to configure individual input ports with declared types and explicitly control how their values appear in the resulting text. Supporting different types across inputs must preserve each input port's declared contract.

Define formatting for numbers, Booleans, objects, arrays, null, and missing values, and how multiple inputs are combined. Determine when the activity executes if its inputs originate on different branches, including whether it needs all inputs or explicitly configured alternatives. Keep optional-value fallback semantics explicit when reviewing the existing coalesce binding operation.

The later review resolves scheduling responsibility through explicit native Parallel, Join, Condition, Loop and Wait activities. Format text consumes inputs when Elsa activates it. Publication validates that the chosen execution structure guarantees required data availability. Data arrival alone must never activate an ordinary activity. Keep conversion, formatting and optional fallback separate.

## Explicit Merge, Join and Race

The 11 December review distinguishes Merge for mutually exclusive alternatives, Join for all expected parallel paths and Race for first arrival with explicit cancellation. Conditional parallelism converges its alternatives through Merge before entering Join. The revised investigation recommends token execution with native Cascade, Merge and Race metadata respectively, subject to publication validation of supported structures. The absence of token WaitAllActive equivalence is not a disqualification.

## Independently typed callable outcomes on Inference

Call Workflow and Inference project each pinned callable outcome onto an independently typed output port. Inference retains one model request and at most one selected callable invocation. A direct model response uses its response port; a child terminal outcome uses that assignment's projected outcome port. Remove the requirement for callable results to satisfy the ordinary response contract.

Use stable callable assignment and workflow outcome IDs, separate from labels and revision strings. Pin all configured outcomes at publication. Dynamic selection only narrows the configured assignment set. Agent retains iterative inference and receives an outcome/value envelope at its model tool boundary, with original call IDs, trusted arguments and authority preserved. Deterministic connections carry the logical value directly.

## Settled port design follow-up

The accepted decisions on explicit Workflow Input/Return, no implicit Return waiting/cancellation, first-class scoped cancellation subscriptions, deterministic Construct Object/Array, the small Failure contract, presence semantics, lexical value/resource lifetimes and three distinct relationship kinds are recorded in [workflow-port-design.md](workflow-port-design.md). They supersede earlier open questions in these notes. Native Race ancestry cancellation is not the intended authoring contract. See [the investigation](elsa-port-investigation.md) for targeted cancellation and native presence experiments and the remaining integration gates. Full implementation has not started.
