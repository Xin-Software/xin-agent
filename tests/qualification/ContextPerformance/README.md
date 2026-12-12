# Context conversion measurements

Run `DOTNET_TieredCompilation=0 dotnet run --project tests/qualification/ContextPerformance -c Release --no-build` after a Release build. Five samples of 200 operations follow warm-up; GC is collected between samples. Values are real public Context mapped through the production Microsoft.Extensions.AI boundary.

This isolates conversion, validation, JSON serialization and replacement. It does not simulate native storage, provider latency or tool execution. Raw samples include allocated bytes, heap, collections and process memory; process memory includes runtime/JIT and prior scenarios.

For admitted end-to-end workflows, run `python3 tests/context_performance.py /absolute/path/to/Release/Xin.Agent.AI samples.json`. It compares Managed Inference and Custom activities on the same governed fixture provider. The wall metric includes request/inspection polling. Database page allocation and WAL file length are not bytes physically written. No claim about model quality or real token savings follows from these fixtures.
