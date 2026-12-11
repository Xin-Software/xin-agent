# Editable workflow examples

These files contain typed authoring definitions, not native Elsa execution exports. Create a draft with `workflow/manage/save`, validate it with `workflow/manage/check`, then publish it with `workflow/manage/publish`. The server produces the immutable native definition. Use the web editor to inspect or modify the published workflow.

- `approve-request.json`: a persisted typed confirmation before returning the original request.
- `read-review.json`: invoke the registered ReadSkill activity using a typed String input and return its String result. Enable the skill module and grant access to the selected skill.

Provider/model selection belongs to activities. Every workflow has an explicit input contract and named terminal outcomes. Historical raw Sequence/Event examples are intentionally removed; no migration is provided.
