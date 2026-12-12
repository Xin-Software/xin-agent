# Harness 1.29.0 integration probe

Run `dotnet run --project tests/qualification/HarnessReview`. This isolated investigation does not add Harness to production or change production package versions.

The fake provider returns an external callable and a local function in one response. With file memory, files, skills, delegation, web search, planning providers, auto-approval and compaction disabled, Harness returns **both** calls unhandled. Changing `DisableApprovalNotRequiredFunctionBypassing` did not change that result. Session serialization restores history, but returning a result for the external call alone leaves the local call unanswered. The comparison with the qualified ChatClientAgent/EnableInvocableFunctionBypassing path exposes only the external call at the durable boundary.

This is not a claim that Harness cannot support external tools at all. Its mixed-call handoff does not match the currently qualified Xin adapter. Adopting it would require a separate handoff integration and qualification. Managed Agent therefore retains ChatClientAgent in this round, as explicitly permitted by the implementation direction. No ungoverned Harness capabilities are enabled.

Raw outputs are retained alongside this probe. These are controlled API observations, not live provider benchmarks. The project is optional investigation qualification and is not in the production solution.
