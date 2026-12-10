namespace Xin.Agent.Core;

internal static class WorkflowConnections
{
    internal static IEnumerable<string> Validate(WorkflowDesign graph, Catalog catalog)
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
        var before = rows.Keys.ToDictionary(
            id => id,
            id => id == graph.Start ? new HashSet<string>() : facts.ToHashSet()
        );
        var after = rows.Keys.ToDictionary(id => id, id => facts.ToHashSet());
        var groups = new Dictionary<string, List<string[]>>();
        Dictionary<string, List<HashSet<string>>> arms = [];
        foreach (var fork in graph.Rows.Where(r => r.Kind == "Parallel"))
        {
            var forkRoutes = fork.Routes.Where(r => r.Id != "failed").ToArray();
            var branches = forkRoutes
                .Select(r => r.To == "$finish" ? [] : Reach(r.To!, fork.Id))
                .ToList();
            arms[fork.Id] = branches;
            foreach (
                var join in rows.Keys.Where(id =>
                    predecessors[id].Length > 1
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
                )
                    groups[join] = incoming;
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
                        var common = after[group[0]].ToHashSet();
                        foreach (var id in group.Skip(1))
                            common.IntersectWith(after[id]);
                        available.UnionWith(common);
                    }
                }
                available.UnionWith(sessionKeys);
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
        foreach (var row in graph.Rows)
        {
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
                        && !(source.Kind == "Call workflow" && source.Tools is [var binding] && catalog.TryCallable(binding, out var target) && target.Output.Exposes(field))
                    )
                        errors.Add($"{row.Id} · {source.Title} has no declared field {field}.");
                }
            }
            Check(row.Text, before[row.Id]);
            Check(row.Provider, before[row.Id]);
            Check(row.Model, before[row.Id]);
            Check(row.ReasoningEffort, before[row.Id]);
            Check(row.Operand, before[row.Id]);
            foreach (var edge in row.Routes)
                Check(edge.Value, after[row.Id]);
        }
        foreach (var branches in arms.Values)
        {
            // A return reached after convergence belongs to the common continuation.
            var owners = new HashSet<int>();
            for (var i = 0; i < branches.Count; i++)
                foreach (
                    var id in branches[i].Where(id => branches.Count(b => b.Contains(id)) == 1)
                )
                    if (rows[id].Routes.Any(r => r.To == "$finish" && r.Value != ""))
                        owners.Add(i);
            if (owners.Count > 1)
                errors.Add(
                    "Parallel routes return competing replies. Combine their values or finish the other routes without a reply."
                );
        }
        return errors.Distinct();
    }
}
