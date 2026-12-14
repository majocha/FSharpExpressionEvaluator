---
name: handover
description: Write lode/tmp/handover.md so that a new session can continue the current work, and bring the lode up to date first. Use when the user asks for a handover, to end or pause a session, or to pass work to another session.
---

# Handover

A new session reads `lode/tmp/handover.md` at its start (see `CLAUDE.md`). Write it for a reader
who knows the lode but not this conversation.

1. Bring the lode up to date. For each change of this session that alters behavior, structure,
   a build step or a known limit, update the related lode file. Remove items of
   `lode/plans/open-work.md` that are done. Add the open items that this session found.
2. Run `git status` and `git log --oneline -5`. Note the branch, the last commit, and the files
   with changes that are not committed.
3. Write `lode/tmp/handover.md` with these sections. Keep it under 80 lines. Leave out a section
   that has no content.
   - **Goal**: what the user asked for, in their terms.
   - **State**: what is done, what is committed, and what is not.
   - **Decisions**: what the user decided, and approaches that were tried and rejected, with the
     reason.
   - **Next steps**: in order, each one specific enough to start without questions.
   - **Verification**: what was tested (unit tests, live checks, net11.0, net48), with results.
     State what was not run.
   - **Traps**: what cost time in this session and is not in the lode yet.
4. If an older `lode/tmp/handover.md` exists, replace it. Keep from it only what is still true.
5. Tell the user the path and a one-line summary.

When a new session completes the work of a handover, it deletes `lode/tmp/handover.md`.
