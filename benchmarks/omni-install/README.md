# Omni install timing

The GitHub Actions workflow compares the pull request head with its base on Linux, Windows, and Apple Silicon macOS. A push to main compares the revisions before and after the push. Each pair runs on the same machine.

## Bundle reconstruction on all three platforms

The workload reconstructs a 48 MiB UnityFS resource from a compressed stock bundle and a published literal pack. The launcher library reads and hashes the source, decompresses reused ranges, inserts changed bytes, recompresses the target and verifies its checksum. The benchmark also checks the output against a fixed SHA-256. All input data is synthetic. Downloads, recovery archives, staging the full install and starting the game fall outside this measurement.

Each sample warms up once and times four reconstructions using the production worker count, with the file cache warm. The driver collects four samples per revision in alternating order. The job summary compares medians and emits a warning when the candidate is at least 20% and 0.1 seconds slower. This is advisory because hosted runner load varies. Build errors and invalid output fail the job. The JSON artifact records the individual samples, commits, platform and fixture hashes.

## Synthetic cold install on Windows and Linux

The second measurement times the regular CLI install command against a disposable stock game on the runner's disk and a local HTTPS release feed. Each sample starts in a new process with empty launcher storage and no recovery ZIP. A single publication supplies the same stock tree, feed manifest and packs for both revisions. Fixture v2 contains 122 UnityFS bundles, 44 media files, 16 shared plugins, an executable, and one file replaced by a new path. A user mod sits outside the release. The bundles range from 64 KiB to 64 MiB of decoded data. One quarter pass through unchanged and the others combine stock ranges with published edits. Each trial therefore exercises both whole-file copies and sustained decompression, patching, recompression and hashing. The original 20-file fixture is a different workload. Compare revisions using the same harness.

Timing starts at the install command and stops when it returns. Afterward the benchmark checks the committed release, every target file, the removed file, the preserved mod, the download requests and the recovery ZIP against the original stock manifest. Publishing the fixture, seeding stock, and these independent checks are outside the timer. The JSON artifact includes the three cold samples per revision, payload and archive sizes, timestamped CLI progress for downloads, backup, staging, publication and cleanup as reported by the revision, and the recipe profiler's phase timings in seconds. Some phases overlap. The same regression warning thresholds apply as above.

This exercises the native installer with a configured test profile and synthetic game-version information. It uses loopback transfer and the host's normal filesystem cache. Storefront prepatching, public-network latency, and launching the game are outside the scenario. A full Linux install can prepare the recovery ZIP alongside bundle reconstruction when using a storefront prepatch overlay. This fixture uses a native stock manifest and those phases run separately on Linux. A full game also puts much more pressure on the filesystem cache. Use the within-run change and the phase traces to investigate regressions. Estimating minutes for a player requires calibration with full installs on comparable hardware and delivery conditions. The native Omni transaction adapter currently supports Windows and Linux, so macOS runs the bundle comparison only.

## Compare older checkouts

In Actions, open **Omni install timing**, select **Run workflow** on a branch containing the benchmark, and enter a baseline and candidate branch, tag or full commit SHA. Both revisions must build with the selected SDK and expose the Omni bundle recipe APIs. Neither needs to contain the benchmark. GitHub enables manual dispatch once the workflow is on the default branch.

To run locally with Python 3.11 or newer and the repository's .NET 11 SDK, use the driver from a checkout containing this benchmark and supply two Updater checkout directories. Use clean checkouts to associate the timings with their recorded commits.

```sh
python3 benchmarks/omni-install/compare.py ../updater-baseline ../updater-candidate --output timing.json
```

For the cold install comparison, use clean, disposable checkouts with the launcher's preparation test fixture and loopback server. The driver builds the launcher test project with the current benchmark and puts disposable stock, downloads and installs beside the output file. Choose an output directory on the disk you want to measure.

```sh
python3 benchmarks/omni-install/compare.py ../updater-baseline ../updater-candidate --cold-install --output cold-install.json
```
