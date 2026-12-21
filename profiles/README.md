# Profiles

Each profile declares its ordered layers in `profile.yaml`. See
[`profile.md`](../tools/dotnet/Sfm.Tools/docs/profile.md) for path conventions, operations,
and launch instructions.

Enable a built mod by adding a layer selecting its payload after the game
layer. Files beside the manifest are only included when a layer selects them.
Unselected settings and logs survive preparation and are reported as extra files.
Windows saves outside the game directory remain shared.
