# Compact performance reports

Each application run creates one directory under `RimClone.Engine/logs/<timestamp>-<pid>/`.
The application prints this directory at startup.

## Files to inspect

1. **`summary.txt`** — first file to send for analysis. It contains run duration, average FPS, frame interval average/p95/max, main-thread LOD update average/p95/max, background selector timings, upload timings, anomaly count and diagnostic-loss counters.
2. **`performance.csv`** — one sample per second. It records frame/LOD timings, LOD distribution and queues, edited storage size, density cache, CPU geometry, GPU buffers, process working set and managed heap.
3. **`events.log`** — startup/shutdown, editor/world/GPU events and throttled anomaly warnings.

For a focused investigation, send `summary.txt`, the newest `performance.csv` and `events.log`. Include `.1` / `.2` rotated files only when the relevant event is older.

## Hard limits

- Event queue: **2,048 entries**. Producers never wait for disk; events are dropped rather than allowing unbounded memory growth.
- Event log: **256 KiB** per file, with two rotated copies.
- Performance CSV: **512 KiB** per file, with two rotated copies.
- Event messages are capped at **1,600 characters**.
- Detailed resource counters are collected **once per second**, not by scanning caches every frame.
- Timing histograms use fixed-size arrays; the report keeps exact average and maximum values and an approximate p95 bucket.

The maximum retained size is approximately **2.25 MiB per run** for the two rotating streams, plus the small summary file.

## Automatic warnings

Warnings are rate-limited to one message per category every five seconds:

| Event | Threshold |
|---|---:|
| Slow frame interval | 50 ms |
| Main-thread LOD update | 8 ms |
| Background LOD selector | 100 ms |
| GPU upload batch | 8 ms |
| LOD mesh queue depth | 24 requests |
| Working-set increase between samples | 256 MiB |

These are diagnostic thresholds, not claims that every threshold crossing is a bug. In particular, frame interval includes the frame pacing/VSync interval; use `lod_main_update_ms` to isolate work performed on the main thread.

## Reading the report

Start with `summary.txt`:

- High **frame p95/max** with low **main LOD update** points away from LOD selection on the render thread.
- High **main LOD update** indicates capture/publication work is consuming the frame.
- High **background selector** duration means the octree selection itself is slow, even if it does not block rendering directly.
- High **GPU upload** duration suggests replacement-buffer upload or synchronization pressure.
- Rising **LOD queue** and **in-flight** counts indicate mesh production is falling behind demand.
- Rising **process working set** with stable GPU payload suggests CPU-side memory growth; compare it with **managed heap** to distinguish managed growth from native allocations.

A non-zero dropped-event/sample count means the logger hit its queue limit. The queue peak and drop counters are included in `summary.txt`.
