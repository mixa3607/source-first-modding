# Research

Each `research/YYYY-MM-DD-<topic>/` (prefixed with the experiment's start date)
owns a bounded investigation, not a supported build dependency.

Start with a short `README.md` or `notes.md` recording:

- The question and relevant input files or dataset.
- Commands, probes, and tool versions needed to repeat the investigation.
- Observations and their evidence, separately from hypotheses.
- Conclusions, limitations, and unresolved questions.

Keep probes beside the notes. Ignore generated scratch/output locally, but
preserve evidence that cannot be regenerated, such as manual annotations or
historical observations. Do not blanket-ignore unique research work.

Experiments may fail and do not need a production framework. When a result
becomes part of a supported workflow, move the maintained implementation into
the relevant dataset, mod, or a purpose-specific `tools/` project, with its own
recipe and checks. Do not import research scratch files from supported builds.
