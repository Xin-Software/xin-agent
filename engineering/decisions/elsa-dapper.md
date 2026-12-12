# Elsa Dapper persistence decision

Elsa 3.11.0 uses Dapper with the pinned SQLite provider for runtime and management stores. This preserves supported native Elsa checkpoint and bookmark behavior while keeping Xin SQLite application state in its own ledger.

Elsa stores the parent instance identifier inside `WorkflowState` while also exposing a relational projection. The pinned provider omits the parent identifier from `instance.ParentWorkflowInstanceId`, so Xin uses `instance.WorkflowState.ParentWorkflowInstanceId` and maintains a branch-local indexed migration for parent queries.

Changing Elsa or its persistence provider requires requalification of migrations, parent filtering, native variables, bookmark delivery and resume behavior. Do not assume the provider projection is corrected until the returned Elsa entity has been tested.
