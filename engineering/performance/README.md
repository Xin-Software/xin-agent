# Performance

Performance workloads are kept only while they exercise the current architecture and can be reproduced. No benchmark result is a service-level guarantee.

## Reproducible entry points

```sh
python3 tests/context_performance.py /absolute/path/to/Release/Xin.Agent.AI
python3 tests/context_queue_performance.py
python3 tests/workflow_values_benchmark.py
python3 tests/workflow_storage_benchmark.py
```

Release builds and controlled process state are required for comparisons. Database page allocation and WAL length are not proof of physical writes. Process RSS includes runtime and JIT state.

## Current measurement areas

- Native working-memory and checkpoint workflows.
- Managed and Custom Inference conversion overhead.
- Context construction and replacement.
- Callable workflow admission and invocation.
- Native bookmark completion and concurrent resume.
- Runtime memory residency and proportional process consumption.

Raw benchmark artifacts should remain beside the scripts only while they document a retained workload and include its environment, command and limitations.
