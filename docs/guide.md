# AniDōki guide

Everything AniDōki does, in detail. The [README](../README.md) has the short version, installation and build steps.

## Features

### Admin and user pages

The AniDōki entry under Dashboard > Plugins opens the administrator settings. It works without Plugin Pages.

To let users connect their own tracking accounts, enable user authentication pages in AniDōki and restart Jellyfin to apply the setting.

**Let users set up their own notifications**, under **Notifications and Toasts**, is on by default. Turned off, users' settings pages show "Your administrator manages notifications." instead of their Notifications section: everyone gets the tracker update toasts, including those for updates that didn't happen, and nothing is sent to Discord. Each user's own choices and webhook are kept, and come back when the switch is turned on again.

Administrators choose which libraries hold anime under **Sync Behaviour**. **Dedicated** libraries are matched normally. **Mixed** libraries sync only titles that carry an AniList, AniDB, MyAnimeList or Kitsu ID, and movies whose TMDB ID the [anime list](https://github.com/Anime-Lists/anime-lists) maps to an anime, and never guess by title. **Off** libraries, and libraries added later until they are given a mode, are not synced, and what you play from them is neither measured nor listed in Sync History. Music and photo libraries are not listed. Users sync only from these libraries, and only the ones they can open in Jellyfin. Until an administrator chooses, every library is scanned as Dedicated.

The admin's **Sync History** lists every user's updates from playback, watched marks and retries over the last 30 days, ten to a page, and can be narrowed to one user; it is read-only. The **User Management** table shows each user's last update and a line for any account that needs attention.

Uninstalling AniDōki through Jellyfin removes its Plugin Pages registration. Restart Jellyfin and refresh open clients as required by the plugin lifecycle. Other plugins' pages and AniDōki's saved settings are preserved. Manually deleting the plugin binaries does not run the uninstall callback.

### Matches

Some trackers split one Jellyfin season into several entries: AniList lists Steel Ball Run as separate "STAGE" entries, for example. AniDōki follows the tracker's sequel chain for these on its own. When that picks the wrong entry, a saved match says exactly which entry and episode each episode syncs to.

- Admins manage **shared matches** under Dashboard > Plugins > AniDōki > Matches. The list can show only seasons whose recent syncs found no entry (**Needs a match**), or where several entries' titles matched equally (**Needs review**), and it offers to re-attach matches left behind by a library rebuild.
- Users correct a season for themselves under **Advanced Settings > Tracker matches** on their personal settings page. A **personal correction** applies to that user alone, and an admin can promote it to the shared match.
- For each tracker, a personal correction comes first, then the shared match, then automatic matching. An episode a saved match does not cover is not synced, rather than guessed.
- **Use saved matches** under **Advanced Settings** is on by default. Turning it off matches every season automatically, without deleting any saved matches.

### Manual sync

Administrators run a sync by hand from the **Manual sync** tab, in either direction: **Tracker → Jellyfin** marks episodes played from one linked tracker's Completed and Watching lists, and **Jellyfin → Trackers** sends each season's highest watched episode to all linked trackers or one of them.

**Preview changes** opens a window showing what that sync would do without changing anything: one row per season and tracker entry, with the entry's current state, the proposed value and the reason. Tick the rows you want and press **Apply** (from trackers, **Mark … played**): changes start ticked. **Lowers progress** lists entries where the tracker is ahead of Jellyfin; they start unticked, a sync never lowers them by itself, and ticking one asks you to confirm first. **Problems** lists what could not be matched or read.

Each ticked row is checked again just before it is written, and one that changed since the preview is skipped rather than written. While the changes are applied, each row shows its result, and **Stop** finishes the row being written and leaves the rest. A preview can be applied once, within a day, and only while it is the newest; otherwise **Refresh preview** makes a new one. **Run sync without preview** applies the current rules straight away, as before. A progress bar below the form follows the latest run; you can leave the page and come back to it.

### Progress popup

The progress popup shows and changes your tracker entries without leaving Jellyfin. Open it with the AniDōki button next to Favourite on a series, season or episode page in an anime library, from the AniDōki entry in the Plugin Pages menu, or from a show's title in a Discord notification.

- **A series** shows its artwork and details, then one pill per linked tracker with its status and progress, plus **All trackers** when two or more are linked. Expand a pill to change **Status**, **Episode Progress** and **Rating**, and on MyAnimeList, AniList and Kitsu the dates and rewatches below. With All trackers, one change sets every tracker; values that differ show as **Mixed**.
- **Loading:** the popup opens as soon as the first tracker answers, and the others fade in as they arrive. You can edit a tracker once it has loaded; **All trackers** waits for all of them.
- **Dates:** a MyAnimeList, AniList or Kitsu panel shows **Started** below Status and **Finished** below Episode Progress, as the tracker has them. An AniList date with only a year or a month shows as written ("2024", "May 2024") and is kept unless you change it. Pick a date to change it, or press **×** to clear it on AniList and Kitsu; MyAnimeList dates can be changed but not cleared. A date cannot be after today, and Finished cannot be before Started. All trackers shows no dates.
- **Rewatches:** on a Completed entry, choose **Rewatching** in Status to start a rewatch; Episode Progress then counts that rewatch. Reaching the last episode, or choosing Completed, finishes it and counts one more rewatch; choosing another status stops it without counting it. AniList and Kitsu show **Total rewatches**, which you can change before syncing. MyAnimeList doesn't report its count, so it shows none.
- **Edits wait until you sync.** **Sync to <tracker>** sends your edits, or Jellyfin's progress when Jellyfin is ahead. **Sync to Jellyfin** marks episodes played up to the tracker's count. From an individual tracker panel, it can also mark mapped episodes beyond that count unplayed. Review the exact list by season before confirming. Unplaying clears those episodes’ Jellyfin play dates. If progress or episode mappings change before the sync runs, the popup asks you to review the updated list. Lowering a tracker's progress warns first. If the entry changed on the tracker since the popup read it, nothing is written and the popup shows the current values. Unsynced edits are kept while the browser tab stays open.
- **Seasons:** a series matched to several entries, one per season or episode range, lists them under the poster. Pick one to see and edit its entries.
- **Related** lists the entries the tracker relates to it, such as sequels, prequels and side stories, and whether each is in your library. It loads after the trackers, with placeholders in its place until then. While a show is airing, the details show its weekday and next episode, from AniList.
- **Matches** shows which tracker entry and episodes each season syncs to, and whether that is automatic, a shared match or your own correction. You change matches in your settings.
- **Your anime**, from the Plugin Pages entry, lists the anime libraries with one tracker's progress beside Jellyfin's, as posters or a list, filtered by type and status, or searched. It covers MyAnimeList, AniList and Kitsu for now. Selecting a title opens it.

A movie counts as one episode, and Sync to Jellyfin marks a movie played but never unplayed. Undo, in toasts and History, never covers a popup edit. Automatic syncs still set a start date at episode 1 and a finish date on completion, so a later automatic update can replace a date you edited, and Kitsu fills in both dates itself when an entry is completed.

Ratings use each tracker's own scale: AniList follows your account's scoring format (100-point, 10-point decimal, 10-point, 5 stars or 3 smileys), Kitsu is out of 10 in steps of 0.5, MyAnimeList, Simkl and Shikimori are out of 10, and Annict has no rating. All trackers offers a rating only when the linked trackers share a scale. Automatic syncs never change a rating.

The popup needs File Transformation, and the administrator's user authentication pages. Only the web client shows it; without File Transformation, the Plugin Pages entry keeps opening your settings page.

### What counts as watched

When you stop playing an episode or movie, AniDōki updates your trackers only if Jellyfin marked it played **and** you actually played it to Jellyfin's resume percentage (90% by default, set by the administrator under **Playback → Resume**).

- Skipping up to 20% of the runtime still counts: almost 5 minutes of a 24-minute episode, in all. Going back to watch a part you skipped gives its time back. [Seek protection](#seek-protection) changes how much.
- Skipping an opening, ending, recap, preview or commercial costs none of that when Jellyfin has a media segment for it, whichever plugin found it. No such plugin is needed; without segments these skips use the 20% like any other.
- Seeking to the credits does not count, even though Jellyfin marks the episode played, unless seek protection is off.
- Resuming from where you left off counts the parts you watched before, after a server restart and on another device too. Landing up to 30 seconds past that place costs nothing. Another device picks them up once the first has not played for 2 minutes; two devices playing at the same time are counted apart.
- An unfinished episode is kept for as long as it takes: there is no time limit, so you can drop one and go on months later. AniDōki keeps the 500 you played most recently.
- Marking an item unwatched forgets the parts you had watched. So does replacing its file with one of another length.
- Watching an episode again counts as a rewatch only when you play it through.
- An episode that has counted does not count again until you start it again, however long its player stays paused or open, on any device, and after a server restart.
- Items shorter than Jellyfin's minimum resume duration (5 minutes by default), and items with no known length, follow Jellyfin's own played mark.
- Some players report too little to measure. See [When a player reports too little](#when-a-player-reports-too-little).

Playback at up to 2× speed counts in full. The log says why a stop did not count; [An episode did not count](#an-episode-did-not-count) shows how to read it.

#### Completion percentage

By default your trackers are updated when the player exits, as above. Under **Sync Behaviour** on your settings page, you can instead choose a **completion percentage** from 60% up to the server's resume percentage, in steps of 5: your trackers are then updated during playback, as soon as you have watched that much. Jellyfin's own watched mark does not change, and the same rules about skipping and seeking apply.

- Stopping at or past your percentage counts too, even when Jellyfin leaves the item unwatched because its own percentage is higher. An episode still updates once.
- A change to your percentage applies from the next thing you play, not to what is playing now. If an administrator lowers the server's resume percentage below yours, that applies at once, and your trackers wait for the player to exit.
- The update comes with the first report from your player that shows enough viewing, so it can be a few seconds late. Some players are only judged [when they stop](#when-a-player-reports-too-little).

Administrators set a **Default completion percentage** under **Sync Behaviour** for users who have not chosen their own; in each user's choices it is marked **(Default)**. It starts at Jellyfin's own, on player exit.

#### Seek protection

**Seek protection**, under **Sync Behaviour**, sets how much you can skip and still have an episode or movie count. The percentage is a share of the runtime and covers all skips together.

| Choice | You can skip |
|---|---|
| Off | Any amount: only the position counts, so jumping ahead counts as watching |
| Relaxed | 40%, about 10 minutes of a 24-minute episode |
| Balanced | 20%, about 5 minutes |
| Strict | 10%, about 2 minutes |

**Recognise skippable media segments** is on by default and keeps skipped openings, endings, recaps, previews and commercials out of that allowance. Turned off, they count like any other skip. It has no effect while seek protection is off, and keeps its value for when you turn protection back on.

Jellyfin gets its media segments from plugins such as Intro Skipper or SkipMe.db. AniDōki only reads the ones Jellyfin has: it never starts a scan or looks them up online, and an opening that two plugins mark is forgiven once.

Administrators set the defaults for both under **Sync Behaviour**: Balanced and on, for new and upgraded servers alike. Your own choice stays when an administrator changes a default; picking the option marked **(Default)**, or setting the switch to the server's default, follows the administrator again. A change applies from the next thing you play.

#### When a player reports too little

AniDōki measures what you watch from the reports your player sends to Jellyfin, normally every few seconds. When some are missing, it never guesses in your favour:

| What the player sends | What decides |
|---|---|
| No session, only a device | Your percentage, but when playback stops and not during it |
| Nothing that tells it from another player | The rules for player exit |
| Only a stop | Jellyfin's played mark and the place where it stopped, against the server's percentage; with seek protection off, against yours |
| Only paused reports, such as a forgotten browser tab | Nothing counts |
| A position but no length for the item | Jellyfin's played mark |

#### Which titles are updated

- **Only update anime on Plan to watch** limits changes to titles already on your plan-to-watch list.
- **Also add anime that isn't on your list**, under it, adds a title you watch that is not on your list at all as Watching. Titles already on another list are still left alone.
- **Rewatch completed anime** treats completed titles you watch again as rewatches. Simkl and Annict do not support it.

### Retries, history and attention

When a tracker is busy or unreachable, AniDōki tries the update again 2 minutes, 10 minutes, 1 hour and 6 hours later, and stops after the fourth try. A restart in the middle of an update runs it again once Jellyfin is back, for the trackers that were not done yet; an update that restarts keep cutting off is run again three times at most.

If AniDōki's own database is busy when you finish an episode, the update is tried again as you go on watching, or at the next restart. The log says so, and says when it gives up.

A rewatch is never counted twice on a guess. When AniDōki cannot tell whether a tracker already counted one, because the connection failed or Jellyfin stopped at that moment, your Sync History shows it as skipped with "This rewatch may already be counted", and you can check the count on the tracker.

A settings page left open while AniDōki was updated cannot save: it says "AniDōki was updated. Reload this page to see the new settings.", so an old page never resets a setting it does not know. Reload the browser tab, then save again.

Your **Sync History**, on your personal settings page, lists your updates from the last 30 days with one line per tracker, such as "AniList updated", "AniList failed, retrying" or "No change needed". When a tracker rejects your sign-in, for example because you revoked AniDōki's access, its account row says so and offers **Sign in again**; nothing is sent to that tracker until you do. The same line appears on the administrator's User Management table.

Two actions sit at the end of an update in your own Sync History. Each is one icon for all the trackers it applies to:

- **Retry now** appears when a tracker is waiting to retry, and runs that retry straight away instead of at its turn. It counts as one of the four tries, not an extra one. If a tracker is limiting requests, its line says when the retry will run instead.
- **Undo** appears when a tracker reads "updated", from playback, a watched mark or a retry. It puts a tracker back where it was before the update, with the same rules as the toast's [Undo](#playback-update-notifications), and its line says what happened. When an update reached several trackers, hover over or tap **Undo** to open a small bubble: choose one tracker's logo, or **All**. Edits made in AniDōki, including an earlier undo, are not undone here.

The administrator's Sync History has neither action.

### Playback update notifications

After playback stops, AniDōki shows a toast in the web session that played the item, saying what each tracker did. Turn **Show tracker update toasts** on or off under **Notifications** in your tracking settings. It is enabled by default.

Web notifications require compatible File Transformation and a web refresh after installation. Plugin Pages is needed for the personal settings page, but is independent of toast delivery. Core synchronization works without either frontend integration.

Toasts show confirmed progress or status, one line per tracker. Annict reports status only. With **Also tell me when a tracker wasn't updated**, also on by default, a toast also appears when an update was skipped, failed or found no matching entry. It gives the reason, such as "Completed, and rewatching is off" or "No entry covers this episode", and what happens next: "Will retry automatically." only when a retry is actually queued for that tracker, or that you need to sign in to the tracker again. An update that was cancelled or stopped early, or a last retry, says it is not retried. "Already up to date" stays silent, as do earlier seasons passed on the way to the one you played and matches you chose to ignore.

Toasts stay visible for six seconds by default, or as long as the administrator sets under **Notifications and Toasts**. They pause while hovered, focused or busy, and can be dismissed. Container fullscreen is supported; video-only fullscreen suppresses the overlay. Native clients do not display these web toasts.

Under the results, a toast offers up to three actions:

- **Undo** puts a tracker back where it was before this update.
- **Edit progress** opens the [progress popup](#progress-popup) for the item you played. It needs the administrator's user authentication pages.
- **Tracking settings** opens your settings. It appears only when your settings page can open, which needs Plugin Pages; the progress popup's settings links follow the same rule.

Undo is offered only for a change AniDōki made, from the toast or card that showed it or from your [Sync History](#retries-history-and-attention). It has these limits:

- It is available for 24 hours.
- If the entry changed on the tracker since, nothing is written to it and the toast or History says so.
- A tracker you have unlinked since is left as it is; the others are still undone.
- It never removes a title from your list, never starts or ends a rewatch, and never changes a rating.
- Jellyfin's watched mark stays as it is.

Undo works from the toast even when user pages are off, and your Sync History lists it as an edit.

### Manual watched confirmations

When an administrator enables watched-checkbox tracker updates, a compatible web session asks **Update trackers?** after you mark an individual episode watched. Jellyfin changes immediately; **Update trackers** approves the tracker update and **Dismiss** leaves trackers alone. Registration starts when the updated web client loads and persists for that authentication session across server restarts. Native and unregistered clients retain automatic manual updates.

Pending confirmations do not auto-dismiss. They expire after two minutes and are not replayed after a server restart. Marking the episode unwatched cancels a pending or queued update; once sending has started, it does not change the tracker, but the card's **Undo** does, as for toasts. Confirmed manual marks only move progress forward and do not restart completed or active rewatches. Bulk marks, movies and another user's marks in an enrolled request require manual sync. Manual sync does not produce these notifications.

### Discord notifications

Each user can enable Discord updates and save their own incoming **Webhook link** under **Notifications** in tracking settings, unless the administrator has turned off [Let users set up their own notifications](#admin-and-user-pages). Use a webhook for a normal Discord text channel ([Discord webhook documentation](https://docs.discord.com/developers/resources/webhook)). AniDoki's name and avatar are fixed. **Preview** shows an accessible library example without sending a message; **Send test** explicitly sends a connectivity test after the settings are saved.

An administrator must set the server **Public address** so the bold show title links back to Jellyfin; in the web client the link opens the show's [progress popup](#progress-popup). Notifications include the episode number and title, a processed poster when available, and confirmed tracker results. Partial results show the other outcomes too. Only meaningful confirmed updates from playback or watched marks are sent; pending prompts, dismissed changes, manual sync and failed-only operations stay silent.

**Send results to Discord** chooses when a result is posted:

- **Always**, the default, posts every result as soon as it is known.
- **When missed** posts only what Jellyfin couldn't show you. AniDōki waits 20 seconds after playback, then:
  - if the Jellyfin app you played on showed the toast, nothing is posted, even if the toast was in a background tab;
  - if it didn't, and the app can show Jellyfin's own messages, the result appears there instead;
  - otherwise it is posted to Discord.

  Results Jellyfin had no toast for, such as a watched mark that updated your trackers straight away or an automatic retry, still post at once. Watched-checkbox confirmations, which you answer on the card itself, are never posted.

Webhook URLs, like tracker tokens and client secrets, are kept in the AniDōki database in the Jellyfin data folder and are never returned to clients. Delivery is bounded and best effort: only explicit Discord rate limits are retried, at most twice. An ambiguous network response is not resent. A rejected webhook pauses that saved revision until it is replaced or a test succeeds. The [AniDōki log](#where-the-logs-are) has a line for each result sent to Discord, and a warning with the reason for each one that could not be.

## Upgrading

### To 3.0

- **Skipping:** everyone starts with [seek protection](#seek-protection) on Balanced and segment recognition on. Earlier versions allowed 10% of the runtime or 3 minutes, whichever was more, so more skipping counts now in anything longer than 15 minutes. Choose Strict for the nearest match.
- **When trackers update:** completion percentages and player-exit choices are kept. A percentage now also counts when you stop past it, even if Jellyfin leaves the item unwatched, so some updates come earlier than they did.
- **Unfinished episodes:** the parts you watch are stored from the first playback after the upgrade. An episode you began earlier goes on from Jellyfin's resume position.
- **Going back:** 2.x still opens the upgraded database, with your accounts, matches and history. It does not use the stored parts of unfinished episodes, and it drops the new skipping choices the next time its settings are saved. To return to exactly how it was, stop Jellyfin and copy the `AniDoki` folder in Jellyfin's data folder and `jellyfin-anidoki.xml` in its `plugins/configurations` folder before you upgrade, and put both back with the old version.

### To 2.0

- AniDōki 2.0 needs Jellyfin 12.4 or newer. Servers on Jellyfin 12.2 keep being offered AniDōki 1.x.
- Anime libraries are now chosen by the administrator alone. On its first start, 2.0 fills the administrator's list from the libraries your users had picked, marks those libraries **chosen by** the users who picked them, and shows a note under Sync behaviour. Review the list, then save or dismiss the note.
- Trackers are now updated only for episodes you actually played (see [What counts as watched](#what-counts-as-watched)), and failed updates are retried.

Downgrading to an earlier version pauses syncing until you upgrade again: newer versions add to AniDōki's database, and earlier versions refuse a database newer than they know. Nothing is deleted.

## Troubleshooting

### Where the logs are

AniDōki writes its own log, `anidoki_yyyyMMdd.log`, next to Jellyfin's in Jellyfin's log folder (`/config/log` in the official Docker image; see [Jellyfin's configuration docs](https://jellyfin.org/docs/general/administration/configuration/) for other installs). Open **Logs** in Jellyfin's admin dashboard to read or download it. A new file starts each day, or at 20 MB, and the last 7 are kept.

Each line starts with the date and time and a level: `INF` for a result, `WRN` or `ERR` when something needs a look, `DBG` for details. The first line of the file says which versions are running and which time zone the times are in. Then comes a label:

```text
[2026-12-24 10:43:21.531] [DBG] [Playback cbc4e91a] "Episode 4" started at 0:00, counts at 70% (ID cbc4e91a-1014-4952-9491-35f7ff60d03c, user d468bb03-9cfc-41f5-a7d4-67e541bcb9ee)
[2026-12-24 10:43:56.926] [DBG] [Sync 683b5432] Updating trackers for "FLCL" episode 4, from Playback cbc4e91a (ID 683b5432-e38b-4fea-a2b3-88a765527bec, user d468bb03-9cfc-41f5-a7d4-67e541bcb9ee)
[2026-12-24 10:43:58.201] [INF] [Sync 683b5432] (AniList) Updated "FLCL" to episode 4, rewatching
[2026-12-24 10:44:04.250] [INF] [Sync 683b5432] Finished "FLCL" episode 4: 3 trackers updated in 7.3 s
```

- `[Playback …]` is one playback of an episode or movie, and `[Sync …]` is one update of your trackers. `[Preview …]`, `[Edit …]` and `[Check …]` are the other things that run on their own. Search for the label, for example `Sync 683b5432`, to find everything one of them did. Its first line names the user and the full ID, and which playback started it.
- Other labels name the part of AniDōki: `[Discord]`, `[Toasts]`, `[Your anime]`, `[Popup]`, `[Matches]`, `[Marks]`, `[Sign-in]`, `[Startup]` and so on.

By default the file also has AniDōki's **debug** lines: why each playback counted or not, how each title was matched, which tracker calls were made and how long each step took. Turn **Write debug lines to the AniDōki log** off under Settings > Advanced to keep only results, warnings and errors. Jellyfin's own log (`log_yyyyMMdd.log`) keeps its usual level either way and still has AniDōki's result lines, without the labels.

### An episode did not count

Search the AniDōki log for the episode's name. With debug lines on, every stop has a "stopped at" line with the reason, and what it was judged on below it. When Jellyfin marked the episode played but AniDōki did not count it, a "Did not count" line follows, with debug lines off too:

```text
[Playback 07d0a21c] "Episode 4" stopped at 23:30, not counted yet
{
  "credited": "17:47 of 18:56 needed",
  "played": "13:03",
  "restored": "0:00",
  "skipped": {
    "recognised": "0:00",
    "other": "10:27",
    "allowed": "4:44"
  },
  "target": "80%, user's choice",
  "seekProtection": "Balanced",
  "reports": 85,
  "matchedBy": "Jellyfin session"
}
[Playback 07d0a21c] Did not count "Episode 4": credited 17:47 of 18:56 needed
```

- **Stopped at:** playback stopped at 23:30 of a 23:40 episode. That alone does not count.
- **Target:** 80% of the episode, 18:56.
- **Played:** 13:03 were watched. **Restored** is what you had watched earlier, on this or another device.
- **Skipped:** 10:27 were jumped over, and Balanced lets 4:44 of that count (20% of the episode). The rest is lost. **Recognised** skips, such as an opening, are listed apart and use none of the allowance.
- **Credited:** 13:03 played and 4:44 of skipping make 17:47, 1:09 short of the target.

Here the user had skipped too much. Watching the skipped part, choosing Relaxed or lowering the percentage would have counted it. Other things to look for:

| The log says | What it means |
|---|---|
| `"judgedBy": "OnlyPaused"` | The player only ever reported being paused, as a forgotten browser tab does |
| `"judgedBy": "NoEvidence"` | The player sent [too little to measure](#when-a-player-reports-too-little) |
| `not finished for Jellyfin` | Trackers update on player exit, and playback stopped before Jellyfin's own percentage |
| `ignored: a later playback went on from here` | Another device continued the episode, and that one is measured |
| `ignored: another playback of it counted` | The episode already counted on another device |
| `Ignoring "…"` | The episode has the ignore tag, is in an **Off** library, or has no anime ID in a **Mixed** one; the line says which. See [Admin and user pages](#admin-and-user-pages) |

### The ID lookup answers for another anime

AniDōki asks an ID service, ARM, for a title's entry on each tracker. If ARM's answer is for a different anime, AniDōki does not use it and logs a warning:

```text
Did not use ARM's answer for AniDB 19433: it is for AniDB 17053
```

It then searches the tracker by title instead, and asks ARM again next time. A title search can miss a season or find nothing; a [saved match](#matches) fixes that season for good.

### Reporting a problem

When you open an issue, include:

- the AniDōki version (Settings > Admin Dashboard > Plugins; a development build looks like `1.7.0.12`) and the Jellyfin version;
- the tracker involved, what you did and roughly when;
- the lines with that `[Playback …]` or `[Sync …]` label in the AniDōki log, with debug lines on.

AniDōki never writes tokens or passwords to its log. The log does contain user IDs and anime titles, so check the excerpt before posting it publicly.
