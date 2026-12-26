Implemented M8 as **SharedRewardRps `v1.0.4`**. Sidecar protocol stays at **v4**.

- Votes, Sidecar packets, acknowledgements, disconnects, and commit completion now wake the draft directly. The 100 ms fallback still handles timers, pings, and retries.
- Uncontested and consolation claims animate together in **220 ms**. The final board blocks input for **550 ms**, or **750 ms** after a fight. A covered board skips the hold, and an interrupted fight falls back after **3.5 seconds** of continuous cover.
- Removed duplicate overlay cleanup and retained the native card award and history paths.

Verified the requested bindings against the installed **`v0.115.0`** game DLL and **RitsuLib `v0.6.19`**. Debug and Release with the `0.114.0` references and Compat with `0.113.0` all built with **0 warnings and 0 errors**. The headless regression passed the wakeup, playback ordering, and single-commit checks. Live multiplayer timing, overlay behavior, and checksum tracking remain unverified.

Updated the [M8 dev notes](D:/Administrator/Desktop/Sts2SharedRewardRps/docs/dev_notes.md:168). No deployment or packaging was performed.