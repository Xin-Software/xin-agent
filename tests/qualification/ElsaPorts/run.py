"""Run isolated Elsa 3.11.0 behavioural probes with a process restart at each step.

These checks assert observed native behaviour, including behaviour Xin must reject
or qualify before exposing it. They do not qualify the proposed Xin port model.
"""
import json
import os
from pathlib import Path
import subprocess
import tempfile

project = Path(__file__).resolve().parent
subprocess.run(["dotnet", "build", str(project / "ElsaPorts.csproj"), "--verbosity", "quiet"], check=True)
binary = project / "bin/Debug/net11.0/ElsaPorts.dll"
state = Path(tempfile.mkdtemp(prefix="xin-elsa-ports-"))
checks = 0


def check(condition, description):
    global checks
    if not condition:
        raise AssertionError(description)
    checks += 1


for mode, reverse in [(mode, reverse) for mode in ["CounterBased", "TokenBased"] for reverse in [False, True]]:
    steps = []
    for phase in ["start"] + ["resume"] * 6:
        result = subprocess.run(
            ["dotnet", str(binary), phase, mode, str(state / (mode + ("-reverse" if reverse else "-forward")))],
            capture_output=True, text=True, timeout=60, check=True,
            env={**os.environ, "PROBE_REVERSE": "1" if reverse else "0"},
        )
        rows = [json.loads(line) for line in result.stdout.splitlines() if line.startswith("{")]
        check(len(rows) == 41, f"{mode}: expected 41 scenarios")
        steps.append({row["name"]: row for row in rows})
    operational = steps[-1]["operational-cancel-join"]
    check(operational["status"] == "Finished", f"{mode}: normal cancellation completion satisfies strict Join")
    check(operational["output"]["joinVisits"] == 1 and operational["output"]["consumeVisits"] == 1, f"{mode}: Join and consumer run once")
    check(operational["output"]["consumedCase"] == "cancelled" and "unexpectedOperation" not in operational["output"], f"{mode}: original cancellation bypasses consumer operation")
    check(operational["output"]["originalEvidence"] in operational["output"]["publishExecutionIds"], f"{mode}: original provenance retained across restart")
    for join in ["WaitAll", "WaitAllActive", "Implicit"]:
        name = "parallel-" + join
        check(set(steps[0][name]["bookmarks"]) == {"left", "right"}, f"{mode}/{name}: two suspended branches")
        check(len(steps[1][name]["bookmarks"]) == 1 and "endVisits" not in steps[1][name]["output"], f"{mode}/{name}: waits for second branch")
        check(steps[2][name]["status"] == "Finished" and steps[2][name]["output"]["endVisits"] == 1, f"{mode}/{name}: completes once after restart")
        loop = steps[4]["loop-" + join]
        check(loop["status"] == "Finished" and loop["output"]["endVisits"] == 2, f"{mode}/{join}: two flowchart iterations")
    race = steps[1]["parallel-WaitAny"]
    check(race["status"] == "Finished" and not race["bookmarks"] and race["output"]["endVisits"] == 1, f"{mode}: WaitAny cancels losing bookmark")
    for join in ["WaitAll", "WaitAllActive", "WaitAny", "Implicit"]:
        row = steps[0]["alternative-" + join]
        if mode == "TokenBased" and join in ["WaitAll", "WaitAllActive"]:
            check(row["status"] == "Suspended" and not row["bookmarks"] and "endVisits" not in row["output"], f"{mode}/{join}: untaken path leaves unresolved join")
        elif mode == "CounterBased" and join == "WaitAll":
            check(row["status"] == "Finished" and "endVisits" not in row["output"], "Counter WaitAll skips downstream")
        else:
            check(row["status"] == "Finished" and row["output"]["endVisits"] == 1, f"{mode}/{join}: alternative continues")
        failed = steps[0]["fault-" + join]
        check(failed["status"] == "Faulted" and "endVisits" not in failed["output"], f"{mode}/{join}: fault prevents downstream")
    present = steps[1]["native-values-True"]["output"]
    check(present["consumerCount"] == 42 and present["consumerText"] == "[1,2]", f"{mode}: native typed ports and variables survive restart")
    absent = steps[1]["native-values-False"]["output"]
    check(absent["consumerCount"] == 0 and absent["consumerText"] is None, f"{mode}: native defaults do not distinguish absence")
    loop = steps[4]["structured-loop"]
    check(loop["status"] == "Finished" and loop["output"]["incrementVisits"] == 2 and loop["output"]["incrementCount"] == 1 and loop["output"]["endVisits"] == 1, f"{mode}: For/Parallel carries native variable across restarts")
    for merge in ["Stream", "Cascade", "Merge", "Converge", "Race"]:
        blocked = mode == "TokenBased" and merge in ["Merge", "Converge"]
        for selected in [True, False]:
            name = f"explicit-{merge}-{selected}"
            final = steps[-1][name]
            check(final["output"]["other-endVisits"] == 1, f"{mode}/{name}: unrelated branch retained")
            if blocked:
                check(final["status"] == "Suspended" and not final["bookmarks"] and "endVisits" not in final["output"], f"{mode}/{name}: invalid all-path join blocked")
            else:
                check(final["status"] == "Finished" and final["output"]["endVisits"] == 1 and final["output"]["alternativesVisits"] == 1, f"{mode}/{name}: exclusive convergence once")
                # End cannot run until both the selected security path and test path finish.
                for step in steps:
                    current = step[name]
                    if "z-tests" in current["bookmarks"] or "a-review" in current["bookmarks"]:
                        check("endVisits" not in current["output"], f"{mode}/{name}: strict join waits")
        name = "explicit-loop-" + merge
        final = steps[-1][name]
        if blocked:
            check(final["status"] == "Suspended" and final["output"]["toggleVisits"] == 1, f"{mode}/{name}: invalid loop join blocked")
        else:
            check(final["status"] == "Finished" and final["output"]["iteration-endVisits"] == 2 and final["output"]["endVisits"] == 1, f"{mode}/{name}: two native iterations complete")
            identities = final["output"]["iteration-endExecutionIds"].strip(",").split(",")
            check(len(set(identities)) == 2, f"{mode}/{name}: distinct native execution identities")
        final = steps[-1]["concurrent-" + merge]
        count = 2 if mode == "TokenBased" and merge == "Cascade" else 1
        check(final["status"] == "Finished" and final["output"]["endVisits"] == count and final["output"]["other-endVisits"] == 1, f"{mode}/{merge}: concurrent mode behaviour")
        if mode == "TokenBased" and merge == "Race" and not reverse:
            first = steps[1]["concurrent-Race"]
            check(first["bookmarks"] == ["z-other"] and first["output"]["endVisits"] == 1, "Race cancels competitor but preserves unrelated wait")
    if not reverse:
        cancelled = steps[1]["targeted-cancel"]
        check(set(cancelled["bookmarks"]) == {"late", "z-other"}, f"{mode}: targeted cancellation preserves unrelated and later waits")
        check(cancelled["output"]["targetStatus"] == "Canceled", f"{mode}: native target status cancelled")
        check(cancelled["output"]["targetTokenCancelled"] is False, f"{mode}: cancelling context does not signal its CLR token")
        check("target" not in steps[2]["targeted-cancel"]["bookmarks"], f"{mode}: targeted bookmark removal survives restart")
    check(steps[-1]["targeted-cancel"]["status"] == "Finished", f"{mode}: targeted cancellation workflow settles")
    print(f"{mode}, reverse={reverse}: 41 scenarios, seven separate processes verified")
print(f"{checks} checks passed. Durable observations retained in {state}")
