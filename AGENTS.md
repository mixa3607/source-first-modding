# Repository rules

## Purpose and scope

- The primary goal is recovering C# sources and making mods for the single target
  game baseline declared in [`game.yaml`](game.yaml). The secondary goal is
  exploring what LLMs can do in reverse-engineering and modding research.
- The pinned game version in `game.yaml` is the only target. Do not add support,
  portability, or compatibility infrastructure for other game versions or games.
- The environment is fixed: WSL and Windows. Prefer Linux tools.

## Structure

- Change the repository structure only when clearly necessary and approved by
  the user. Organize work by its owner and purpose, not by language:
  - `original/`: immutable game baseline and its verification.
  - `vendor/`: third-party tools and their local acquisition/build recipes.
  - `extracted/`: extracted datasets and their recipes.
  - `unity-project/`: pinned submodule pointer (`sources/`, `update = none`) to the standalone Unity Git LFS repository and reusable starter template (`template/`).
  - `mods/`: mod sources, assets, and builds.
  - `profiles/`: configurations and game trees for running selected mods.
  - `research/`: experiments, notes, and evidence.
  - `tools/`: maintained, purpose-specific utilities.
  - `docs/`: repository-wide development conventions and accepted libraries.
- Keep temporary files with the component that owns them. Component-specific
  contracts belong in its documentation, not here.

## Research and promotion

- Keep each experiment entirely inside `research/YYYY-MM-DD-<topic>/` (using the
  experiment's start date) until its viability has been established. Its only
  mandatory documentation is a README.
- Only the user decides whether an experiment is accepted into the supported
  workflow and its files may move outside the experiment directory.
- Research need not be reproducible. Before promotion, provide reproducible
  scripts; supported workflows must not depend on research scratch files.
- Content-level nondeterminism is acceptable if the results are committed and
  explicitly documented as unstable. Incidental binary differences such as
  embedded build timestamps do not count as content changes.

## Files and write boundaries

- Never modify `original/files/` or launch the game there. Read-only integrity
  checks are allowed. Do not change the baseline manifest to make a check pass.
- Always agree with the user before regenerating existing outputs outside
  research. Use a research directory for hypothesis checks instead.
- In research, existing results may be deleted or overwritten without asking
  if they are tracked by Git or temporary. Ask first for other existing results.
- Files created by the agent during the task may be removed freely.
  Other deletions necessary for the task do not require separate approval,
  subject to the research rule above, but must be explicitly listed in the
  response. This includes deleted files that were already tracked by Git.
- Never modify an immutable source through a hard link; replace the destination
  independently when making an override.
- Do not blanket-ignore all generated files: unstable results may need to be
  committed. Keep disposable temporary files out of Git.

## Languages, dependencies, and execution

- Supported choices are Python with uv, TypeScript with Deno, and .NET.
  Choose the most native solution for the task. If Python and a non-Python
  option are equally suitable, choose the non-Python option.
- Prefer existing libraries over reimplementing their functionality.
- Follow the applicable conventions in [`docs/`](docs/README.md), including
  the accepted libraries in [`.NET conventions`](docs/dotnet-conventions.md).
- Bringing tools into the repository is allowed. Installing software on the
  host requires explicit approval.
- Supported recipes must pin tool versions or commits and must not use
  `latest`. Research may use arbitrary versions.
- Running tools, games, mods, and experiments is allowed. Agree with the user
  first if a run is clearly expected to take more than 30 minutes.
- Paid external APIs require prior approval with an approximate request count.

## Tests

- Working code plus the instructions to run it is a complete deliverable. A
  component does not need tests to be accepted.
- Test only invariants that are expensive to check by hand and costly to break:
  data loss, writes outside the owned tree, non-idempotent synchronization,
  escaping paths, destructive operations.
- Never reshape production code for testing: no interfaces, dependency
  injection, seams, injected writers, clocks, or path mappers added only to make
  something callable from a test. Never add a test flag or test-only code path.
  Test the real entry point or do not test it.
- Do not test library behavior or one-line helpers. A bug fix adds one
  reproducing test. The whole suite must stay readable in one sitting.

## Git and task boundaries

- If pre-existing uncommitted changes are present, ask the user what to do with
  them before proceeding. Do not silently include them in the agent's commit.
- Commit automatically when the changes form a meaningful update for a fresh
  clone. Working code and its run instructions are such an update; tests are not
  required to make a commit meaningful. Keep unrelated changes out of the commit.
- Discuss before committing more than 50 MB of added or modified files in
  total for a task. This threshold applies to all data, including binaries,
  game data, and third-party tools.
- Work locally in the current branch. Switch branches only on request; do not
  push or open pull requests without a request.
- Small related fixes are allowed, but explicitly mention them in the response.
  Do not turn the task into unrelated cleanup or migration.

## Documentation

- Write repository documentation in English. It may be written by hand;
  explanatory Markdown does not need a generator.
- Use Mermaid fenced code blocks (`mermaid`) for all diagrams in repository
  documentation; do not use ASCII or `text`-block diagrams.
- Keep this file focused on the project's goals and enduring rules.
  Keep the root README focused on getting started; document specific tools, mods,
  commands, and operational details beside their owner.
- Document intent, contracts, and invariants. Do not document what `ls`, `grep`,
  a manifest, or a project file already answers: no file trees, no dependency or
  version lists, no command output, no changelog, no architecture essay. The
  owner of that fact is the code, manifest, or lockfile; a README links to it.
- A doc line that one file move or one version bump can invalidate must not
  exist. If a change forces you to edit prose describing mechanism, the prose was
  the problem: mechanism lives in code, contract lives in the README.
