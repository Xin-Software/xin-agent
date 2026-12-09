# Deployment trust boundaries

For execution and persistence, see the [architecture guide](architecture.md).

| Boundary | Enforced control | Residual exposure |
|---|---|---|
| API callers | Header credentials, loopback binding, separate ownership and operator authority, durable scoped idempotency | Local tokens authorize anyone who holds them. Host and proxy administrators are trusted |
| Provider calls | Per-attempt transaction, bounded complete request estimate, completion cap, disabled SDK retries and cancellation | One provider may exceed an estimate or report no usage. The ledger preserves the reservation and execution stops |
| Local command | Trusted executable and fixed argv, private filesystem/process/user namespaces, cleared environment, bounded time, address space, output and open descriptors | Shared /usr and the kernel are trusted. Unrestricted network requires a separate host grant |
| Whitelisted command egress | The command sees only Unix sockets for exact numeric address/port pairs. Bound the lifetime, connections and bytes. Direct IP traffic stays isolated | An approved destination controls its responses. Protocol-level privileges remain the destination's responsibility |
| External operations | Configured origin and paths, response limits, redirect rejection, durable create key, status recheck after callbacks | The remote service owns effects, cancellation and any required human action. Keep its credentials least-privileged |
| Journal and telemetry | Owner-scoped bounded queries, monotonic per-run cursor, stable trace identity and optional independent OTLP export | Prompts, session history, run results and signed input values are sensitive at rest. The host relies on OS file permissions |
| Live authorization | Operator credential, exact fixed operation digest, deadline, single consumption and interrupted recovery | No live model stream is resumed after process loss. Investigate unresolved provider consumption before retrying |

The execution supervisor checks cancellation before starting or resuming work and signals the active invocation after recording the cancellation. Journal writes precede provider and external side effects. Terminal completion is accepted only from a matching pinned workflow with its bounded result. External failure cancels the Elsa wait before projecting failure. Durable approval, publish/selection and model tests run with offline fixtures.
