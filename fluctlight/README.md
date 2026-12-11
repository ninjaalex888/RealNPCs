# FluctlightDB memory archive (optional, experimental)

RealNPCs gives each person twelve memories and drops the weakest when a thirteenth comes. This optional add-on keeps the ones that
go, and brings the one that fits the moment back when the AI model words someone's thought.

**It's off as it comes, and nothing changes unless you turn it on.** No thread starts, nothing is written, no request is changed.
It needs the AI model on (`[Mind] Language = true`) because the model's prompt is the one thing that reads it, and a small local
helper running beside the game. Nothing leaves your PC: the helper only listens on `127.0.0.1`, RealNPCs only talks to an address on
your own PC, and the helper refuses anything that comes from a web page.

[FluctlightDB](https://github.com/voxmastery/FluctlightDB) is an open-source (MIT / Apache-2.0) memory engine that runs inside a Python
process on your PC: no server to host, no cloud, no model to download. Here it is only the place the archive lives.

## Set it up once

1. Install Python 3.9 or newer from python.org (tick "Add python.exe to PATH").
2. Double-click `install-fluctlight.cmd` in this folder. It makes a Python environment beside it (about 60 MB) and installs
   `fluctlightdb` and `fluctlightdb-native` into it. Nothing else on the PC changes; delete the folder to remove it all.
3. In `RealNPCs.ini`, under `[Mind]`, set `FluctlightMemory = true` (and `Language = true` if it isn't).

## Each time you play

Double-click `start-fluctlight-bridge.cmd` before the game and leave its window open. The archive is kept in
`Documents\Rockstar Games\Red Dead Redemption 2\RealNPCs\fluctlight-brain` (`--data` moves it). If the helper isn't running, the log
says so once (`FluctlightDB memory: nothing answers at ...`), the thoughts go on without it, and it's tried again each minute.

## What it does, exactly

- **Keeping.** Every few seconds RealNPCs sends the memories its people hold that the archive hasn't got, as a plain sentence each
  (`brawl involving Earl and Hollis in Valentine, at the saloon; they saw it; it troubled them`), under that person's id. Word that hasn't
  reached someone yet isn't sent. Sending the same memory again in a later session is harmless: the helper checks and stores it once. At
  each new game day the archive is asked to `sleep()`, FluctlightDB's consolidation.
- **Using.** Every request to the AI model about a person (their thoughts, their choices, Talk answers, the talk between two people) is
  built in one place, `Engine.LanguageRequestFor`. There, the people in sight, the person it's about and the place are looked up in that
  person's archive, in the background. The answer is kept two minutes and used by the next request of the same kind (so the first one after
  a change has nothing extra). The best match they no longer hold in their twelve replaces the second of the two "Remembers:" lines the
  prompt carries, with how long ago it was. The prompt is no longer than before: it still shows two.
- **What it doesn't do.** It only ever adds to what the model is told. It never waits on the helper (a lookup that doesn't come in time just
  adds nothing). It doesn't change what a person actually holds, their save, diaries, letters, or the written lines that are shown when the
  model is off, slow or fails its checks.
- **Limits, honestly.** FluctlightDB recalls by words and association: a memory comes back when the moment shares names or places with
  it, not when it only means something similar. The model's cache key doesn't include memories' exact words (Language.CacheKey), so a
  thought already kept for the same situation isn't reworded. Checked here on Linux with FluctlightDB 0.5.22; the Windows launchers
  and the in-game effect haven't been run (see the pull request for what was).

## Settings (`[Mind]` in `RealNPCs.ini`)

| Key | As it comes | |
| --- | --- | --- |
| `FluctlightMemory` | `false` | the whole thing, on or off |
| `FluctlightUrl` | `http://127.0.0.1:8793` | where the helper listens; only `127.0.0.1` / `localhost` / `[::1]` are used |

## The helper's API

`fluctlight_bridge.py` is a small standard-library HTTP server (`GET /health`, `POST /remember`, `POST /recall`, `POST /sleep`); the
docstring at its top has the shapes. Anything else that wants to ask what the people remember can use it too.

## Tests

```
pip install fluctlightdb fluctlightdb-native      # and the .NET SDK (8 or newer)
bash tests/fluctlight/run.sh                      # the helper's tests, the C# tests, and the C# tests against the real helper
```

`tests/fluctlight/FluctlightTests` compiles `Core/*.cs` alone (no game DLLs needed), so it runs anywhere .NET does.
