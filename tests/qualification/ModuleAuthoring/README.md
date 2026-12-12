
## Native persistence and history investigation

`--fail-native-save` installs a qualification-only fault injector. Creating `fail-save` in the temporary state directory makes a resumed save serialize an invalid operational case; `tests/workflow_native_memory.py` verifies that authoritative SQLite values survive unchanged. Never configure this module in production.

`--history-probe --persistence-probe` shadows native semantic journal entries and commit notifications while preserving all production admission/evidence logic. `tests/native_history.py <new-directory>` compares Release capture configurations; `tests/native_history_integrations.py <new-directory>` inspects existing Agent/Inference/loop/background Debug journeys. Use fresh private directories and do not run timing comparisons alongside builds or qualification. The investigation does not replace the public history API or remove correctness-bearing journal records. See `docs/execution-history-investigation.md`.

Set `XIN_HISTORY_STRUCTURED=1` for Construct Object chains carrying structured conversation-like payloads instead of Format Text chains. This exercises existing object contracts; it does not implement Context.
