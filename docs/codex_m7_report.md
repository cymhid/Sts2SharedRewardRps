Implemented M7 for SharedRewardRps `v1.0.3` with Sidecar protocol `v4`.

- The host waits for every connected peer’s final-round acknowledgement. An early client commit waits for queued results and in-flight playback, with a watchdog for stalled playback.
- A showdown interrupted by Deck, Map, or Pause restarts when the draft is visible again. Claimed cards and relics stay dimmed in their original slots with bright winner portraits across RePick rounds. The final board holds for 1.2 seconds.
- Contested cards rise above the spotlight through a temporary canvas transform, keeping their native grid holders and hover inspection intact.

Debug and Release against RitsuLib `0.114.0` and Compat against `0.113.0` each built with **0 warnings and 0 errors**. The headless harness passed the queued and in-flight commit regression. Live rendering, multiplayer timing, and the native `0.113.x` runtime still need in-game verification. [M7 development notes](D:/Administrator/Desktop/Sts2SharedRewardRps/docs/dev_notes.md:155)

Nothing was deployed or packaged.