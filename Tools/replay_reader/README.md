# Replay reader

Turns a server replay into one JSON object per line: a measurement of the round every 30 seconds, plus events such as
deaths, game rules, announcements and new antagonists as they happened. It is meant for tuning the round director
against rounds that were played before the round recorder existed.

    Tools/replay_reader/read_replay.sh replay.zip round.jsonl

It needs Linux, git, unzip and the .NET SDK. The first replay from each game version takes several minutes, because
a replay can only be read by the version that recorded it. The script checks that version out in
`../replay_reader_builds`, or in the folder given as the third argument, and reuses it after that.

**The output contains usernames, user IDs, character names and chat. Don't publish it.**

## What to watch out for

- Uplink balances are often out of date, so telecrystals left to spend can't be trusted.
- Subverted laws, uplink purchases and objective progress are not in replays. The round recorder has them.
- Air alarms and machines that are destroyed disappear, so compare their totals with the start of the round.
- Game rules appear when they are added, which can be some time before anything happens.
