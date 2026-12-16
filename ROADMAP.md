# Roadmap

AniDōki is built in small phases that can each be verified on their own. Each phase is planned in detail against the latest code before work starts, so the scope of later phases may change.

| Phase | Scope | Status |
|---|---|---|
| 1 | Uninstall cleanup, dashboard entry and icon, card artwork, README logo | Shipped |
| 2 | Visual refresh and a basic toast for confirmed tracker updates | Shipped |
| 2 follow-up | Manual watched confirmation and personal Discord embeds | Shipped |
| 2.5 | Hardening: secure storage for tracker tokens, background syncs, and reliability fixes | Shipped |
| 3 | Episode-range mappings, shared defaults and personal overrides | Shipped |
| 4 | Read-only manual-sync preview, then applying selected changes | Shipped |
| H4 | Hardening: clearer logs, tidier internals and measured performance fixes, with no change to what is synced | Shipped |
| 5 | Live playback updates, per-user thresholds, reliability and history, adding unlisted anime | Shipped |
| 6 | Progress popup with ratings, and a library of your anime; start dates and rewatches follow in Phase 8 | Shipped |
| 7 | Toasts when a tracker wasn't updated, Undo and Edit progress from the toast, and Discord only when Jellyfin missed the result | Shipped |
| 8 | Dates and rewatches in the progress popup, unmarking episodes, Retry now and Undo from History, and fixes to the new notifications; in three releases | Fixes, Retry now and Undo from History shipped; popup dates, rewatches and unmarking ready for 2.5.0 |
| H8 | Playback hardening for more reliable tracker updates across seeks, resumes and interruptions, with configurable seek protection and recognition of skipped intros and endings | Planned after Phase 8 |
| 9 onwards | The progress popup for more trackers, native-client support and toasts, and holding updates until a tracker sign-in is fixed | Later |

Some principles hold across every phase:

- Never silently reduce progress on a tracker.
- Re-check current state before applying a change.
- Treat a rewatch as its own cycle.
- Report only results the tracker confirmed.

Have an idea or a problem that doesn't fit here? Open an issue.
