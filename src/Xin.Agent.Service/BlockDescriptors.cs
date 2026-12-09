namespace Xin.Agent.Service;

public sealed record BlockDescriptor(
    string Kind,
    string[] Fields,
    string[] Exits,
    string[] Inputs,
    string[] Outputs,
    bool Human = false,
    bool DynamicExits = false
)
{
    public static readonly BlockDescriptor[] All =
    [
        new("Text input", ["text"], ["done"], [], ["answer"], true),
        new("Choice", ["text"], ["Option A", "Option B"], [], ["answer"], true, true),
        new("Confirmation", ["text"], ["approve", "reject"], [], ["answer"], true),
        new(
            "Agent",
            ["text", "model", "tools", "memory", "schema"],
            ["done"],
            ["task"],
            ["result"]
        ),
        new("Inference", ["text", "model", "memory", "schema"], ["done"], ["prompt"], ["result"]),
        new("Condition", ["text", "op", "operand"], ["true", "false"], ["value"], ["result"]),
        new("Set variable", ["text", "op", "variable"], ["done"], [], ["result"]),
        new("Parallel", [], ["Branch A", "Branch B"], [], [], false, true),
    ];
    public static IEnumerable<BlockDescriptor> Available =>
        All.Where(b => Catalog.Supports("agent") || b.Kind is not ("Agent" or "Inference"));
}
