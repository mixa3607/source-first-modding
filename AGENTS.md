# Repository rules

## Purpose and scope

- Primary goal: recover C# sources and make mods for the single target game
  baseline declared in [`game.yaml`](game.yaml). Secondary goal: explore what
  LLMs can do in reverse-engineering and modding research.
- Environment is fixed: WSL and Windows. Prefer Linux tools.
- Change the repository structure only when clearly necessary and approved by
  the user. Organize work by owner and purpose, not by language; keep temporary
  files with their owner and component-specific contracts in that component's
  documentation.

## Research and promotion

- Keep each experiment inside `research/YYYY-MM-DD-<topic>/` (start date) with
  a `README.md` until promoted by the user; provide reproducible scripts before
  promotion, and never let supported workflows depend on research scratch files.
- Content-level nondeterminism is acceptable if committed and documented as
  unstable (incidental build timestamps do not count).

## Files and write boundaries

- Never modify `original/files/` or launch the game there (read-only checks are
  allowed). Never alter the baseline manifest to make a check pass.
- Agree with the user before regenerating existing outputs outside `research/`.
- Deletions necessary for the task do not require separate approval (except
  untracked non-temporary results inside `research/`), but list every deleted
  file—including tracked ones—in the response.
- Never modify an immutable source through a hard link; replace the destination
  independently when creating an override.
- Do not blanket-ignore all generated files; keep disposable scratch out of Git.

## Languages, dependencies, and execution

- Supported stacks: Python with `uv`, TypeScript with `Deno`, and `.NET`
  (prefer non-Python when equally suitable). Follow [`docs/`](docs/README.md).
- Reuse existing libraries and shared layers rather than reimplementing; keep
  one source of truth for shared invariants and cross-language contracts.
- Bringing tools into the repo is allowed; installing host software, runs
  expected to exceed 30 minutes, and paid external APIs (with approximate
  request count) require prior approval.
- Supported recipes must pin tool versions or commits (never `latest`);
  research may use arbitrary versions.

## Quality and tests

- Run `./tools/check.sh` and complete a two-pass self-review (correctness/edge
  cases + reuse/duplication/size/logic drift) before committing; settle shared
  contracts before parallelizing subagents (see `.agents/skills/sfm-code-review`).
- Working code plus run instructions is a complete deliverable; tests are not
  required for acceptance. Test only high-cost invariants (data loss, escaping
  paths, non-idempotent sync, destructive operations) and add one reproducing
  test per bug fix.
- Never reshape production code for testing (no test-only interfaces, DI seams,
  flags, or injected clocks/writers). Test the real entry point or skip it;
  keep the test suite readable in one sitting.

## Git and task boundaries

- Ask before proceeding if pre-existing uncommitted changes exist; never fold
  them into your commit.
- Commit locally on the current branch when changes form a meaningful update
  for a fresh clone; never switch branches, push, or open PRs unless asked.
- Discuss before committing more than 50 MB of added or modified files total.
- Small related fixes are allowed if explicitly listed in the response; avoid
  unrelated cleanup or migration.

## Documentation

- Write repository docs in English; use Mermaid fenced code blocks (`mermaid`)
  for all diagrams (no ASCII/`text` diagrams).
- Document intent, contracts, and invariants only—no file trees, version or
  dependency lists, command outputs, changelogs, or mechanism essays that one
  file move or version bump would invalidate.
