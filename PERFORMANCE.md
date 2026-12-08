# M1 performance qualification

No physical frame-time, thermal, battery, input-latency or gameplay memory benchmarks have been collected. No preset has a measured advantage yet. The app reports the process footprint and available process memory separately from installed physical RAM.

Measure a fresh boot, second launch, world creation/reload, ordinary traversal and a projectile-heavy boss encounter. Keep device orientation, rendering scale, screen refresh, game build, mods, player state and world constant. Record sample duration, median / p95 / p99 frame time, peak footprint, available process memory and thermal state at start and finish. Recheck saving and graphics after every optimization. The ordinary-play objective is 60 FPS, corresponding to a 16.7 ms frame budget.

On the Linux qualification host, decoding and hashing the 866-bank stream took 13.0 s with approximately 102 MiB peak RSS. The source and atlas audit, including desktop dimension matching, took 4.64 s with approximately 859 MiB peak RSS. The latter includes file-backed mappings. Both are single host observations with the owned Build 993 data. The iPad's conversion footprint, rendering time, thermal behavior and gameplay remain unmeasured.
