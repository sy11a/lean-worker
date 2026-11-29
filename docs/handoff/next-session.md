# Handoff (lean-worker), 2026-11-29: the opencode 2 runtime

## Position
- Decided by the operator on 2026-11-29: `docs/decisions/0001-opencode-2-first.md` (D1-D22). Do not reopen them;
  a decision changes only on the operator's word.
- `docs/spec/opencode-2-runtime.md` is a DRAFT written from those decisions by the research coordinator
  (sy11a_investigations). Its last section, "To finalize", is the work list.
- Evidence: sy11a_investigations `opencode-2-first/article.md`, `lab.md`, `lab/stub.mjs`, `notes/` (master `3a16ec9`).
- This session is the lean-worker work orchestrator. It is also the pilot track of D21, later, on its own v2 home.
- Installed 2026-11-29: the current `sy11a-unit-run` / `sy11a-unit-notify` (sy11a_investigations #131). Nothing else
  of phase 0 is done. No v2 binary is installed anywhere.
- The main checkout has an uncommitted `install.sh` change and `install.sh.bak-2026-11-25-relaunch-section` that are
  not from this work; ask before touching them.

## Hard limits
- Never start an opencode 2 binary without `HOME` and all four `XDG_*` variables pointing into its own home: a plain
  start rewrites the shared 48 GB v1 database, and the v2 installer overwrites `~/.opencode/bin/opencode`.
- `sy11a_proxyctl`, `sy11a_egressctl` and `sy11a_securityLabs` are not interrupted: no unit of theirs is stopped, no
  file of theirs is edited, the v1 binary, database and `~/.config/opencode/plugins` stay as they are (D2).
- The analyzers coordinator has priority on worker and heavy slots (`sy11a-slot status` before launching).

## Next step
1. Finalize the specification ("To finalize" items 1-4) as one docs pull request.
2. File the issues of phases 0-2 here and in `sy11a_tools` (item 5); close or fold the ones the spec replaces (item 6).
3. Start phase 0 and phase 1 (the harness) in parallel. Harness first: no port pull request without a harness case
   that is red before and green after (D19).

## Open questions for the operator
- None blocks the next step. The six items "Left to the harness" in the decision record are answered by phase 1 and
  phase 2, and reported to the operator when measured.
