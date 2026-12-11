# Typed tool compositions

Register the referenced tools and configure the authorised workspace/provider before publication. These are editable authoring definitions; publish through workflow management rather than copying them into the native-definition directory.

Publish `independent-review` first. Select its exact published revision on the Call Workflow activity in `reviewed-workspace-iteration`, then publish that iteration. Select the iteration's exact revision on the Loop activity in `reviewed-workspace`. Replace the visible `SELECT-PUBLISHED-REVISION` placeholders through those activity selectors.

The review loop carries an explicit task, attempt count and feedback object. Each iteration works, verifies and calls the independent review. It returns findings when review and verification succeed, repeats after rejection, and returns unresolved findings after two attempts. Operational failures propagate separately. Loop-local activity results never supply a later iteration.

`statistics` formats typed numeric properties. `file-processing` constructs tool arguments without interpolated JSON and returns the count as text after retaining an artifact. `workspace-assistant` explicitly assigns its tools and skill. Real provider execution requires the configured model; publication tests alone do not establish model quality or successful repair.
