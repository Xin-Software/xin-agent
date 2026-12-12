using Elsa.Expressions.Models;

namespace PortProbe;

// Tests declaration versus production using the installed native memory APIs.
// This is not a proposed presence adapter or a durability test.
internal static class PresenceProbe
{
    public static void Check()
    {
        var register = new MemoryRegister();
        var reference = new MemoryBlockReference("value");
        if (register.HasBlock("value"))
            throw new InvalidOperationException("Fresh memory unexpectedly declared.");
        register.Declare(reference);
        if (!register.HasBlock("value") || reference.Get(register) != null)
            throw new InvalidOperationException("Unexpected unassigned native memory.");
        reference.Set(register, null);
        if (!register.HasBlock("value") || reference.Get(register) != null)
            throw new InvalidOperationException("Unexpected explicit null native memory.");
        foreach (var value in new object[] { 0, false, "" })
        {
            reference.Set(register, value);
            if (!Equals(reference.Get(register), value))
                throw new InvalidOperationException("Native value lost its logical type.");
        }
    }
}
