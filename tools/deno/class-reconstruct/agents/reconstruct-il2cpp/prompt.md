Reconstruct `{{fullType}}` in `{{candidateFile}}` until `{{mcpPrefix}}_check_candidate` returns `STATUS: PASS`. Start by
calling `{{mcpPrefix}}_get_task_context()`.

{%- if previousOverrideFile %}

A verified reconstruction from the previous game baseline is available as a read-only reference at
`{{previousOverrideFile}}`. Use it to understand structure, naming, and recovered logic, but verify every method against
the new baseline native facts and do not copy any `[Sfm.Reconstruction(...)]` attribute into `{{candidateFile}}`.

{%- endif %}
