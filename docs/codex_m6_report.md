Implemented **SharedRewardRps v1.0.2**. Reloaded combat rooms now finish entering before the shared draft opens. Relic tooltips stay beneath the hovered icon, and tile readiness preserves selectability.

Players can switch votes until the last active seat votes. Portraits follow votes to items, Skip, and the local player’s personal alternative. Glitter now follows the card winner in both previews and awards, while personal fallback preserves the original offers. Multiplayer peers need v1.0.2 for Sidecar protocol v4.

**Verification passed.** Debug and Release with RitsuLib `0.114.0` and Compat with RitsuLib `0.113.0` each built with zero warnings and errors. The [headless suite](D:/Administrator/Desktop/Sts2SharedRewardRps/.decompiled/m3check/run.cmd) passed vote switching, solo AI, detached reward cancellation, and both Glitter transfers through save/reload into the next combat draw pile.

The live three-player reload and Godot UI remain unverified. The Compat build used the installed `0.114.0` game DLL, so I kept the legacy dependency schema pending `0.113.x` loader verification. [M6 development notes](D:/Administrator/Desktop/Sts2SharedRewardRps/docs/dev_notes.md:132)

No deployment or packaging was performed.