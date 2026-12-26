---
name: sfm-pipeline
description: >-
  Entry point and stage router for the SFM (Source-First Modding) pipeline.
  Use when the user asks to onboard, run, resume, or check the reverse-engineering,
  Unity recovery, or BepInEx modding pipeline for a Windows Unity game (IL2CPP x64 or Mono x64/x86)
  (e.g. "help me run game X through the pipeline and start writing mods").
---

# SFM Pipeline Router

Follow the canonical operator runbooks in `docs/runbooks/` (do not improvise stage order or skip operator gates):

1. Read `docs/runbooks/README.md` for triage rules, stage routing, and mandatory operator approval gates.
2. Inspect `STATUS.md`, `game.yaml`, and `AGENTS.md`, then run `./tools/doctor.sh`.
3. Open and follow the runbook matching the first incomplete stage in `STATUS.md` (or `docs/runbooks/stage3-mods.md` if Stage 1b is done and the user wants a runtime mod immediately):
   - Stage 0: `docs/runbooks/stage0-onboarding.md`
   - Stage 1: `docs/runbooks/stage1-extraction.md`
   - Stage 2: `docs/runbooks/stage2-source-loop.md`
   - Hard-Lock #2: `docs/runbooks/unity-handoff.md`
   - Stage 3a: `docs/runbooks/stage3-unity-recovery.md`
   - Stage 3b: `docs/runbooks/stage3-mods.md`
4. Whenever running Windows binaries (`Unity.exe`, `git.exe`, game `.exe`), PowerShell, or heavy NTFS operations on `/mnt/<drive>/...`, follow `docs/runbooks/wsl-windows-interop.md`.
