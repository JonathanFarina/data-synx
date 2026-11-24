# DataSynx — instructions for Claude sessions

Before doing anything in this repo:
1. Read `docs/GUARDRAILS.md`. Its rules are non-negotiable.
2. Read the last entry of `docs/SESSION-LOG.md` and the unticked items in `docs/PLAN.md`.
3. Check `docs/OPEN-QUESTIONS.md` for anything still unanswered that affects the next item.

Then follow the session loop in `docs/README.md`: pick the next PLAN item whose deps are ticked (or built earlier in the same stage), build it **directly on `main`** (no PRs, D-30), prove it with its own tests, and log the session. The full check and CI run once per stage (D-62); items are ticked then, and a red check is fixed before the next stage.

Never tick a PLAN item unless it meets the Definition of Done (GUARDRAILS §G5). Never force-push, rewrite history, touch real cloud accounts or credentials, or publish a release without Jon's explicit confirmation in the current session.
