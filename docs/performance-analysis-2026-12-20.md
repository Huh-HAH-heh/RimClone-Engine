# Terrain performance and seam analysis — 2026-12-20

Source run: [`20261220-145638-637-14024.zip`](https://github.com/Huh-HAH-heh/logs/blob/main/20261220-145638-637-14024.zip) in `Huh-HAH-heh/logs`.

This report is based on that GitHub archive, not on the unrelated ZIP that was attached to the conversation.

## 1. Run summary

- Duration: 260.5 s.
- Frames: 21,239.
- Average: 81.8 FPS.
- Frame interval: 12.224 ms average, p95 <= 20 ms, maximum 520.396 ms.
- Main-thread LOD update: 0.812 ms average, p95 <= 4 ms, maximum 513.615 ms.
- Background LOD selector: 176 completed selections, 129.7 ms average, p95 <= 250 ms, maximum 3,265.130 ms.
- GPU upload batch: 0.015 ms average, p95 <= 4 ms, maximum 12.748 ms.
- Working set: 40.8 MiB at start, 862.7 MiB peak.
- Managed heap: 1.0 MiB at start, 661.3 MiB peak.

The workload is not dominated by the ordinary VMA upload call. In the retained event sample, 610 indexed uploads averaged approximately 0.060 ms per call, while terrain command recording averaged approximately 2.43 ms with around 1,050 draw calls. The renderer still iterates chunks on CPU and records direct indexed draws, so GPU-driven visibility and indirect submission remain more promising than tuning the already-short upload call.

## 2. LOD and work backlog

The run remained heavily concentrated at maximum detail:

- Roots: 1,296.
- Leaves: median 80,914; p95 81,432.
- 1 m leaves: median 80,624.
- 2 m leaves: median 255.
- 4 m and 8 m leaves: effectively absent.

The worker backlog was persistently high: queued requests median 96 and in-flight work around 97. The recorded worker count was 1. This means the queue was saturated and the camera LOD pipeline had only one mesh worker in this run. Increasing queue capacity alone would only retain more snapshots and increase memory pressure; first measure capture cost, worker service time, queue latency and staleness separately.

### Metric naming correction

The old CSV column `lod_pending_capture` did not measure pending snapshot captures. In code, `TerrainLodBuildCoordinator.PendingCaptureCount` was an alias for `_missingPackets`. The new CSV calls this `lod_missing_packets` and exposes separate:
- `lod_capture_regular_backlog`
- `lod_capture_urgent_backlog`
- `lod_capture_retry_backlog`

This prevents a large missing-mesh count from being mistaken for a queue of snapshots already captured.

## 3. Synchronization and command submission

The old `FRAME_FENCE_STALL` timer started before `WaitForFence` and stopped after both retired-buffer cleanup and preview-result draining. It therefore included CPU post-fence work and was not a pure GPU fence wait.

The new instrumentation times these independently:
- `frame_fence_wait_ms`
- `retired_buffer_drain_ms`
- `preview_queue_drain_ms`

Do not compare the old event duration directly with the new pure fence wait. A fresh run is needed.

The direct terrain draw path still iterates active chunks and issues `DrawIndexed` for each draw range. The run's approximately 2.4 ms command-recording average and roughly one thousand terrain draws make GPU culling plus `DrawIndexedIndirectCount` a priority after the new measurements are validated. This should be implemented first on existing CPU-generated meshes; it does not require GPU meshing to begin.

## 4. Current spatial/data model

There are three different granularities. They should not be conflated:

1. **SDF storage page:** 16³ source samples. It is an editable/storage unit, not a render object.
2. **LOD mesh patch:** the active camera path uses `chunkCells = 32`; its world-space extent grows with LOD stride. It is the local surface extraction, cache invalidation and rebuild unit.
3. **Meshlet:** a render cluster built inside a material/flags range, currently with limits of 64 vertices and 124 triangles (minimum target 32). The resident chunk currently retains meshlet bounds only; local vertex-reference and triangle payload is not retained for drawing.

A monolithic world mesh is not a good replacement for these local patch boundaries:
- a small brush could require rebuilding and uploading a much larger surface;
- streaming/residency and visibility become coarse;
- LOD transitions and local topology updates become harder to publish safely;
- one huge draw range does not provide the per-cluster culling needed for the target GPU-driven renderer.

The scalable direction is to preserve spatially local patches as the update/invalidation unit, but pack their GPU payload into a few persistent device-local arenas. GPU descriptors reference ranges in those arenas. Meshlets become the fine-grained visibility/render unit, not the source-data partition. Indirect submission removes the CPU loop over each visible patch/range. This provides batching without losing local edits.

An adaptive octree or adaptive surface representation can later make the extraction patches spatially non-uniform. The existing adaptive mesher is not the production camera mesher and should not be promoted as part of this seam fix; keep the active Transvoxel route until adaptive mixed-resolution seam tests are reliable.

## 5. Brush seam diagnosis and current correction

Two independent sources of visible tearing were identified in the existing code.

### A. Packet-local geometry preview

The old `TerrainFastLodDeformer` moved vertices and rebuilt normals independently inside each mesh packet. A packet does not own the complete neighborhood of a shared boundary vertex. In particular, its `Smooth` operation built a 1-ring adjacency only from that packet's indices. Two adjacent packets could therefore compute different displacements or normals for their coincident boundary vertices.

Correction:
- Geometry-changing preview modes (Raise, Lower, Carve, Fill, Flatten, Smooth) no longer deform packet vertices independently.
- The committed surface remains visible while the actual SDF edit is being prepared and remeshed.
- Topology-neutral material Paint preview remains enabled.
- The brush cursor/affected-area overlay remains separate from committed geometry.

This intentionally trades immediate geometric preview for crack-free shared boundaries. The real geometry is replaced after coherent source remeshing.

### B. Independent same-LOD root publication

The prior publication grouping joined roots only when a Transvoxel transition dependency connected them. The run logged `roots=1296 groups=1296 transitionDependencies=0`, so same-LOD neighboring roots were commonly singleton publication groups. A density edit that crossed an ordinary root boundary could thus publish one side before the other.

Correction:
- Keep each committed edit's changed source bounds.
- Expand the edit bounds by a conservative LOD-scaled halo.
- Join all current publication roots intersecting those bounds into one atomic group, in addition to existing Transvoxel dependencies.
- Keep the edit grouping active across frames and selector revisions until every affected root has applied the same revision and packet generation.
- Log `editAtomicRoots` and `maxGroupRoots` for the next run.

The active parent/coarse representation remains visible until the affected group is ready. The intent is to avoid a partially swapped boundary, not to rebuild the entire world.

## 6. Low-overhead profiling added on this branch

The profiler uses fixed-size arrays of atomic counters. Timed calls do not allocate strings or perform disk I/O. Once per second the main thread drains aggregates into the existing bounded asynchronous log writer.

New resource samples:
- process CPU normalized percent and core-equivalent use;
- managed allocation rate (MiB/s);
- private bytes;
- GC heap and fragmentation;
- Gen0/Gen1/Gen2 collection deltas.

New per-stage totals, maxima, call counts and optional transferred MiB:
- snapshot capture;
- SDF sampling;
- Transvoxel surface extraction;
- total worker build;
- meshoptimizer preparation;
- worker queue latency;
- brush application;
- preview deformation;
- VMA buffer creation/copy/flush;
- terrain command recording;
- pure frame-fence wait;
- retired-buffer draining;
- preview queue draining.

Interpretation:
- Stage time is CPU wall-clock time. Worker-stage totals can exceed one second because workers execute concurrently.
- `worker_build_ms` includes meshing plus mesh preparation; `mesh_optimization_ms` is a nested subset and must not be added to worker-build time.
- `gpu_buffer_upload_ms` measures the CPU-side VMA allocation/map/copy/flush call and bytes supplied. It is **not** GPU execution time.
- Vulkan timestamp-query timings and actual hardware GPU busy/idle measurements are still future work. Query results must be consumed asynchronously, without stalling frames.

## 7. Next measurement and implementation order

1. Run the same camera path and a brush stroke crossing a known patch/root boundary. Confirm the new CSV header and queue columns.
2. Check `frame_fence_wait_ms` separately from the two CPU drain stages.
3. Compare `snapshot_capture_ms`, `sdf_sampling_ms`, `surface_extraction_ms`, `worker_build_ms`, `mesh_optimization_ms` and `worker_queue_wait_ms`.
4. Confirm the edit log reports more than one `editAtomicRoots` when a stroke crosses a root boundary and that coverage changes only after all roots have applied.
5. Only then tune worker count/capture budget. Do not increase the queue limit simply to hide service-rate saturation.
6. Implement GPU indirect culling/submission against the existing mesh data before GPU SDF meshing. The measured CPU command-recording overhead is the strongest current reason to take that step.
7. Keep patch update granularity, but migrate GPU storage to arenas and keep meshlets as render clusters.

## 8. Verification status

The GitHub changes are committed to `feature/gpu-driven-terrain`. This environment has no .NET SDK, so a Release build and terrain tests were not run here. The updated preview test and boundary regression tests must be run locally before calling the seam correction verified.

## 9. Fresh run: 2026-12-20 16:39 UTC

Source archive: [`20261220-163949-462-6260.zip`](https://github.com/Huh-HAH-heh/logs/blob/main/20261220-163949-462-6260.zip) from `Huh-HAH-heh/logs`.

- Duration 233.6 s; 20,893 frames; 89.8 average FPS.
- Frame interval 11.13 ms median, p95 up to 33 ms, maximum 669.814 ms. Main-thread LOD update median approximately 1.19 ms, p95 up to 4 ms, maximum 660.731 ms. Background selector: 480 completed runs, 54.6 ms average, 2,891.6 ms maximum.
- Worker count stayed at 1. Queue and in-flight counts were saturated at 96 and 97; missing packets median 47,439 / p95 50,446. The selected set had roughly 81k leaves, mostly 1 m. This points to a geometry-production/publication backlog, not a lack of selected LOD coverage.
- Resource pressure was significant: managed heap peak approximately 790 MiB, private bytes peak approximately 1.46 GiB, allocation rate peak 610.9 MiB/s. Median process usage was about 1.43 CPU cores.
- Per-second summed stage counters: SDF sampling median 880.3 ms/s; worker build median 1,000.9 ms/s; surface extraction median 89.8 ms/s; mesh optimization median 19.8 ms/s; CPU-side GPU buffer upload median 0.85 ms/s. Worker-build and queue-wait values are accumulated across jobs/workers, not single-operation latency. Upload remains a minor cost compared with CPU sampling/building.
- Terrain command recording was about 48.3 ms/s median across the run. A retained event showed 2,210 draw calls / 2,128 visible chunks / 3,062 resident chunks in 2.19 ms, confirming the current renderer still records direct indexed draws on CPU.
- A recorded local brush sequence was reconciled several seconds after its first commit in this run. The user's shorter ~0.5 s symptom is not a single fixed latency in this trace; queued mesh work and missing packets are the consistent signals.
- Several fence stalls of roughly 17–25 ms were present, but there are no Vulkan GPU timestamp queries. The profiler's `gpu_buffer_upload_ms` remains CPU-side VMA allocation/map/copy/flush time, not GPU execution time.

### Empty-region hypothesis and correction

The camera selector could cache a node as surface-free after evaluating a sparse 3×3×3 lattice. A narrow valley or ridge between those probes could therefore be omitted until a brush edit invalidated the cached state and forced a local rebuild. This is a credible explanation for square holes that resolve after editing.

The current fix has two safeguards:
1. `TerrainSourceHierarchy` adds an interleaved X/Z probe lattice for 32–128 m candidate nodes and distinguishes analytical field-bound proofs from sample-based empty heuristics.
2. `TerrainLodSelector` treats a sample-based empty result as a distant optimization only. As soon as the node's projected footprint becomes visibly large, it is split and re-evaluated instead of remaining permanently cached as empty.

A synthetic narrow-valley regression test exercises a case that the old 3×3×3 lattice missed. This is a targeted mitigation, not a mathematical proof that no procedural feature can ever be missed; future source changes should add feature-specific conservative bounds or more exact interval tests.

### Throughput and GPU changes

- Settings schema 22 migrates schema-21 diagnostic settings back to the production profile: 2–6 LOD workers, 32 nodes/frame and 2.5 ms capture budget. Queue capacity was deliberately not increased because that would only retain more snapshots and increase memory pressure.
- Physical-device selection now ranks compatible Vulkan devices by device type and actual mesh-shader feature support plus indirect-count extension availability. This only selects and reports capabilities; it does not yet use mesh shaders or GPU indirect drawing.
- The dominant remaining work is still CPU SDF evaluation and Transvoxel mesh generation. Moving this work to GPU requires a distinct GPU-resident source/meshlet representation, compute or mesh pipeline, explicit synchronization, and a CPU reference fallback. The current CPU indexed path is retained until parity and hardware validation pass.

## 10. Screenshot follow-up: stale LOD coverage and wireframe

- The screenshot's red and cyan lines are the renderer's intended hidden/visible wireframe passes: red uses a depth-test-disabled pipeline; cyan uses a depth-tested pipeline. Therefore the two colors alone do not prove overlapping LODs.
- A real stale-coverage gap was found in the scene publisher. It only created root buckets for the latest selector commands. An old active root omitted from the new command set had no publication bucket and could never be retired. Root publication now also creates empty buckets for all old active roots that are not present in the new selection. These retired-only buckets join the atomic publication groups and remove stale old meshes when the replacement group is ready.
- The per-frame ready-packet publication cap increased from 8 to 24. The source mesh remains unchanged; this reduces the rate limit between worker completion and coverage activation.
- Wireframe generation is expensive by design: each source triangle becomes three line segments, and every active chunk is submitted in both hidden and visible passes. Benchmark LOD generation with wireframe off, then separately profile wireframe overhead.
- This source-level fix has not yet been runtime-validated. The next log should include `LOD_RETIRED_ONLY_ROOTS`, `LOD_ROOT_COVERAGE_PUBLISH`, `LOD_UPLOAD_BATCH`, `lod_missing_packets`, `lod_workers`, `worker_build_ms`, `sdf_sampling_ms`, `gpu_buffer_upload_ms`, `terrain_command_record_ms`, `managed_heap_mb` and frame-time percentiles.
