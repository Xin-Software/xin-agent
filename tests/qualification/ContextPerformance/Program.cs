using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Xin.Agent.AI;
using Xin.Agent.Core;

Console.WriteLine(JsonSerializer.Serialize(new { runtime = Environment.Version.ToString(), architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(), processors = Environment.ProcessorCount }));
foreach (var count in new[] { 1, 16, 64 })
{
    var messages = Enumerable.Range(0, count).Select(i => new ChatMessage(ChatRole.User, i + new string('x', 512))).ToArray();
    var context = ContextMessages.Write(messages);
    var encoded = JsonSerializer.SerializeToUtf8Bytes(context);
    Measure("map_to_provider", () => ContextMessages.Read(context));
    Measure("map_from_provider", () => ContextMessages.Write(messages));
    Measure("serialize", () => JsonSerializer.SerializeToUtf8Bytes(context));
    Measure("restore_and_validate", () => { var value = JsonSerializer.Deserialize<JsonElement>(encoded); ContextContract.Validate(value); return value; });
    Measure("replace", () => ContextMessages.Write(messages.Take(Math.Max(1, count / 2))));
    void Measure(string operation, Func<object> action)
    {
        for (var i = 0; i < 30; i++) _ = action();
        for (var sample = 0; sample < 5; sample++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var collections = GC.CollectionCount(0);
            var timer = Stopwatch.StartNew();
            for (var i = 0; i < 200; i++) _ = action();
            timer.Stop();
            var process = Process.GetCurrentProcess();
            Console.WriteLine(JsonSerializer.Serialize(new { count, bytes = encoded.Length, operation, sample, microseconds = timer.Elapsed.TotalMicroseconds / 200, allocatedBytes = (GC.GetAllocatedBytesForCurrentThread() - allocated) / 200, gen0 = GC.CollectionCount(0) - collections, heap = GC.GetTotalMemory(false), rss = process.WorkingSet64, peak = process.PeakWorkingSet64 }));
        }
    }
}
