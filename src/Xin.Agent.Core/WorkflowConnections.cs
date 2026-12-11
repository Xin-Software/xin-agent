namespace Xin.Agent.Core;

internal static class WorkflowConnections
{
    internal static IEnumerable<string> Validate(WorkflowDesign graph, Catalog catalog, Action<WorkflowRow, HashSet<string>>? inspect = null)
    {
        var rows = graph.Rows.ToDictionary(r => r.Id);
        var forward = graph.Rows.ToDictionary(
            r => r.Id,
            r => r.Routes.Where(e => e.To != "$finish").Select(e => e.To!).ToArray()
        );
        var predecessors = rows.Keys.ToDictionary(
            id => id,
            id => rows.Keys.Where(source => forward[source].Contains(id)).ToArray()
        );
        if (graph.UsesExplicitScheduling)
        {
            var degree = predecessors.ToDictionary(p => p.Key, p => p.Value.Length);
            var ready = new Queue<string>(degree.Where(p => p.Value == 0).Select(p => p.Key));
            var visited = 0;
            while (ready.TryDequeue(out var id))
            {
                visited++;
                foreach (var next in forward[id].Distinct()) if (--degree[next] == 0) ready.Enqueue(next);
            }
            if (visited != rows.Count) return ["Explicit scheduling currently requires an acyclic graph. Use a qualified explicit Loop once occurrence-scoped values are available."];
        }
        HashSet<string> Reach(string start, string stop)
        {
            HashSet<string> seen = [];
            Stack<string> todo = new();
            todo.Push(start);
            while (todo.TryPop(out var id))
                if (id != stop && seen.Add(id))
                    foreach (var next in forward[id])
                        todo.Push(next);
            return seen;
        }
        var facts = rows
            .Keys.Concat(
                graph.Rows.Where(r => r.Kind == "Set variable").Select(r => r.VariableKey())
            )
            .ToHashSet();
        facts.UnionWith(graph.Data?.Variables.Select(v => v.Key) ?? []);
        if (graph.Data != null)
        {
            facts.UnionWith(rows.Keys.Select(id => "failure." + id));
            facts.UnionWith(graph.Rows.SelectMany(r => r.Routes.Select(e => TypedWorkflow.PortKey(r, e.Id))));
        }
        var before = rows.Keys.ToDictionary(
            id => id,
            id => id == graph.Start ? new HashSet<string>() : facts.ToHashSet()
        );
        var after = rows.Keys.ToDictionary(id => id, id => facts.ToHashSet());
        var groups = new Dictionary<string, List<string[]>>();
        Dictionary<string, List<HashSet<string>>> arms = [];
        Dictionary<string, List<HashSet<string>>> concurrent = [];
        foreach (var fork in graph.Rows.Where(r => r.Kind == "Parallel"))
        {
            var forkRoutes = fork.Routes.Where(r => r.Id != "failed").ToArray();
            var branches = forkRoutes
                .Select(r => r.To == "$finish" ? [] : Reach(r.To!, fork.Id))
                .ToList();
            arms[fork.Id] = branches;
            concurrent[fork.Id] = branches;
            foreach (
                var join in rows.Keys.Where(id =>
                    predecessors[id].Length > 1
                    && (!graph.UsesExplicitScheduling || rows[id].Kind == "Join")
                    && id != fork.Id
                    && !Reach(graph.Start, fork.Id).Contains(id)
                )
            )
            {
                var guaranteed = new HashSet<string> { join };
                while (true)
                {
                    var added = 0;
                    foreach (
                        var node in graph.Rows.Where(r =>
                            r.Id != fork.Id && !guaranteed.Contains(r.Id)
                        )
                    )
                        if (
                            node.Routes.All(e => e.To != "$finish" && guaranteed.Contains(e.To!))
                            && guaranteed.Add(node.Id)
                        )
                            added++;
                    if (added == 0)
                        break;
                }
                if (forkRoutes.Any(r => !guaranteed.Contains(r.To!)))
                    continue;
                var incoming = forkRoutes
                    .Select(r =>
                        r.To == join
                            ? new[] { fork.Id }
                            : Reach(r.To!, join).Intersect(predecessors[join]).ToArray()
                    )
                    .ToList();
                if (
                    incoming.All(g => g.Length > 0)
                    && incoming.SelectMany(g => g).Distinct().Count() == predecessors[join].Length
                    && (graph.Data == null || incoming.Sum(group => group.Length) == predecessors[join].Length)
                )
                {
                    groups[join] = incoming;
                    var untilJoin = forkRoutes.Select(r => Reach(r.To!, join)).ToList();
                    if (untilJoin.Sum(a => a.Count) < concurrent[fork.Id].Sum(a => a.Count))
                        concurrent[fork.Id] = untilJoin;
                }
            }
        }
        var sessionKeys = graph.Rows.Where(r => r.Kind == "Set variable" && r.VariableScope == "session")
            .Select(r => r.VariableKey()).ToHashSet();
        bool changed;
        do
        {
            changed = false;
            foreach (var row in graph.Rows)
            {
                HashSet<string> available = [];
                if (row.Id != graph.Start)
                {
                    foreach (
                        var group in groups.GetValueOrDefault(row.Id) ?? [predecessors[row.Id]]
                    )
                    {
                        if (group.Length == 0)
                            continue;
                        HashSet<string> Incoming(string id)
                        {
                            if (graph.Data == null) return after[id];
                            var edges = rows[id].Routes.Where(e => e.To == row.Id).Select(e => TypedWorkflow.OnOutcome(rows[id], e.Id, before[id])).ToArray();
                            var intersection = edges[0];
                            foreach (var edge in edges.Skip(1)) intersection.IntersectWith(edge);
                            return intersection;
                        }
                        var common = Incoming(group[0]).ToHashSet();
                        foreach (var id in group.Skip(1))
                            common.IntersectWith(Incoming(id));
                        available.UnionWith(common);
                    }
                }
                if (graph.Data == null) available.UnionWith(sessionKeys);
                else available.UnionWith(graph.Data.Variables.Where(v => v.InitialValue.ValueKind != System.Text.Json.JsonValueKind.Undefined).Select(v => v.Key));
                if (!before[row.Id].SetEquals(available)) changed = true;
                before[row.Id] = available;
                var produced = available.ToHashSet();
                produced.Add(row.Id);
                if (row.Kind == "Set variable")
                    produced.Add(row.VariableKey());
                if (!produced.SetEquals(after[row.Id]))
                {
                    after[row.Id] = produced;
                    changed = true;
                }
            }
        } while (changed);
        List<string> errors = [];
        if (graph.UsesExplicitScheduling)
        {
            foreach (var row in graph.Rows)
            {
                if (row.Kind == "Race")
                {
                    var inputs = new TypedWorkflow(graph, catalog).RaceInputs(row);
                    if (inputs.Length < 2 || inputs.Select(p => p.Row.Id).Distinct().Count() != inputs.Length)
                        errors.Add($"{row.Id} · Race requires at least two distinct producer activities, each with one connected outcome.");
                    var expected = inputs.Select(p => WorkflowOutcome.PortId(row.Id, p.Row.Id)).ToHashSet();
                    if (!row.Routes.Where(r => r.Id != "failed").Select(r => r.Id).ToHashSet().SetEquals(expected))
                        errors.Add($"{row.Id} · Add the independently typed Race outcome ports from contract discovery.");
                    var pending = new Stack<string>(forward[row.Id]);
                    var checkedPaths = new HashSet<string>();
                    while (pending.TryPop(out var next))
                    {
                        if (!checkedPaths.Add(next) || rows[next].Kind == "Wait for settlement") continue;
                        if (rows[next].Kind == "Return") errors.Add($"{row.Id} · Race selects a winner but does not settle losing work. Use Wait for settlement before Return.");
                        foreach (var target in forward[next]) pending.Push(target);
                    }
                }
                if (row.Kind == "Join" && graph.Rows.Any(candidate => candidate.CancellationSources is { Length: > 0 } && Reach(candidate.Id, "").Contains(row.Id)))
                    errors.Add($"{row.Id} · A cancelled path cannot supply a strict Join token. Use Wait for settlement for cancellation-aware convergence.");
                if (row.Kind == "Join" && (!groups.TryGetValue(row.Id, out var incoming) || incoming.Count < 2 || incoming.Any(g => g.Length != 1)))
                    errors.Add($"{row.Id} · Join requires one guaranteed contribution from every parallel branch. Converge conditional alternatives with Merge before Join.");
                if (row.Kind == "Merge" && concurrent.Any(fork => fork.Value.Count(arm => arm.Contains(row.Id)) > 1))
                    errors.Add($"{row.Id} · Merge accepts mutually exclusive paths, not concurrent parallel contributions. Use Join to synchronise parallel branches.");
                if (predecessors[row.Id].Length > 1 && row.Kind is not ("Join" or "Merge" or "Race" or "Wait for settlement"))
                    errors.Add($"{row.Id} · Multiple execution paths require an explicit Merge for alternatives or Join for parallel branches.");
            }
        }
        foreach (var row in graph.Rows)
        {
            inspect?.Invoke(row, before[row.Id]);
            void Check(string? template, HashSet<string> available)
            {
                foreach (
                    System.Text.RegularExpressions.Match m in WorkflowDesign.Binding.Matches(
                        template ?? ""
                    )
                )
                {
                    var key = m.Groups[1].Value;
                    var field = m.Groups[2].Value;
                    if (key == "input")
                    {
                        if (row.Id == graph.Start || groups.ContainsKey(row.Id))
                            errors.Add($"{row.Id} · Select a named upstream output for {m.Value}.");
                        continue;
                    }
                    if (key == "vars")
                        key += "." + field;
                    if (!available.Contains(key))
                        errors.Add(
                            $"{row.Id} · {m.Value} is not available on every incoming route."
                        );
                    if (
                        rows.TryGetValue(key, out var source)
                        && field is not ("" or "answer" or "result")
                        && !(source.Schema?.ContainsKey(field) == true)
                        && catalog.SelectedTool(source)?.Exposes(field) != true
                        && !(source.Kind == "Call workflow" && source.Tools is [var binding] && catalog.TryCallable(binding, out var target) && target.Output?.Exposes(field) == true)
                    )
                        errors.Add($"{row.Id} · {source.Title} has no declared field {field}.");
                }
            }
            if (graph.Data != null)
            {
                try { new TypedWorkflow(graph, catalog).Check(row, before[row.Id]); }
                catch (InvalidDataException e) { errors.Add($"{row.Id} · {e.Message}"); }
                continue;
            }
            Check(row.Text, before[row.Id]);
            Check(row.Provider, before[row.Id]);
            Check(row.Model, before[row.Id]);
            Check(row.ReasoningEffort, before[row.Id]);
            Check(row.Operand, before[row.Id]);
            foreach (var edge in row.Routes)
                Check(edge.Value, after[row.Id]);
        }
        foreach (var (forkId, branches) in arms)
        {
            if (graph.Data != null)
            {
                var parallelRows = concurrent[forkId].Select(branch => branch.Select(id => rows[id]).ToArray()).ToArray();
                for (var i = 0; i < parallelRows.Length; i++)
                {
                    var writes = parallelRows[i].Where(r => r.Kind == "Set variable").Select(r => r.VariableKey()).ToHashSet();
                    foreach (var other in parallelRows.Where((_, index) => index != i).SelectMany(r => r))
                    {
                        var bindings = other.Routes.Select(e => e.Return).Append(other.Value).Append(other.Right)
                            .Concat(other.ToolArguments?.Values.OfType<Dictionary<string, ValueBinding>>().SelectMany(args => args.Values) ?? Enumerable.Empty<ValueBinding>())
                            .Concat(other.BoundArguments?.Values ?? Enumerable.Empty<ValueBinding>())
                            .Concat(other.InferenceSettings?.Values ?? Enumerable.Empty<ValueBinding>());
                        if (WorkflowDesign.Human(other.Kind) && other.Value == null)
                            bindings = bindings.Append(new ValueBinding("template", System.Text.Json.JsonSerializer.SerializeToElement(other.Text)));
                        var reads = bindings.OfType<ValueBinding>().SelectMany(b => b.Sources());
                        if (writes.Contains(other.VariableKey()) || reads.Any(read => writes.Any(key => read == key || read.StartsWith(key + ".", StringComparison.Ordinal))))
                            errors.Add($"{other.Id} · Concurrent branches access the same variable while one branch writes it.");
                    }
                }
            }
            // A return reached after convergence belongs to the common continuation.
            var owners = new HashSet<int>();
            for (var i = 0; i < branches.Count; i++)
                foreach (
                    var id in branches[i].Where(id => branches.Count(b => b.Contains(id)) == 1)
                )
                    if (rows[id].Routes.Any(r => r.To == "$finish" && r.Value != ""))
                        owners.Add(i);
            if (graph.HasExplicitBoundary && branches.SelectMany((branch, i) => branch
                .Where(id => branches.Count(b => b.Contains(id)) == 1 && rows[id].Kind == "Return")).Any())
                errors.Add($"{forkId} · Return may execute while another parallel branch remains active. Synchronise all branches before Return.");
            if (owners.Count > 1)
                errors.Add(
                    "Parallel routes return competing replies. Combine their values or finish the other routes without a reply."
                );
        }
        return errors.Distinct();
    }
}
