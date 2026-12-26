Implemented M3. Combat rewards now resolve in order: shared relics, shared cards, then personal rewards. The card draft uses native card visuals, tooltips, and RPS hand animations. It supports cross-class filtering, eligible consolation picks, personal alternatives, and solo AI teammates.

Both the **v0.114.0 build** and the **v0.113.0 RitsuLib reference build** passed with **0 warnings and 0 errors**. Headless checks passed for pool merging, voting, consolation, timeout and disconnect handling, and synchronized alternative execution. An upgraded, enchanted cross-class card survived a vanilla save/load round trip and entered the winner’s next combat draw pile.

Live overlay rendering, multiplayer checksums, and the v0.113.x game runtime remain unverified. Nothing was deployed.

[Dev notes](D:/Administrator/Desktop/Sts2SharedRewardRps/docs/dev_notes.md:69) · [Headless verification runner](D:/Administrator/Desktop/Sts2SharedRewardRps/.decompiled/m3check/run.cmd)