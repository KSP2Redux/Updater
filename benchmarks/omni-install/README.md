# Omni install timing

The GitHub Actions workflow compares the pull request head with its base on Linux, Windows, and Apple Silicon macOS. A push to main compares the revisions before and after the push. Each pair runs on the same machine.

The workload reconstructs a 48 MiB UnityFS resource from a compressed stock bundle and a published literal pack. The launcher library reads and hashes the source, decompresses reused ranges, inserts changed bytes, recompresses the target and verifies its checksum. The benchmark also checks the output against a fixed SHA-256. All input data is synthetic. Downloads, recovery archives, staging the full install and starting the game fall outside this measurement.

Each sample warms up once and times four reconstructions using the production worker count, with the file cache warm. The driver collects four samples per revision in alternating order. The job summary compares medians and emits a warning when the candidate is at least 20% and 0.1 seconds slower. This is advisory because hosted runner load varies. Build errors and invalid output fail the job. The JSON artifact records the individual samples, commits, platform and fixture hashes.

## Compare older checkouts

In Actions, open **Omni install timing**, select **Run workflow** on a branch containing the benchmark, and enter a baseline and candidate branch, tag or full commit SHA. Both revisions must build with the selected SDK and expose the Omni bundle recipe APIs. Neither needs to contain the benchmark. GitHub enables manual dispatch once the workflow is on the default branch.

To run locally with Python 3.11 or newer and the repository's .NET 11 SDK, use the driver from a checkout containing this benchmark and supply two Updater checkout directories. Use clean checkouts to associate the timings with their recorded commits.

```sh
python3 benchmarks/omni-install/compare.py ../updater-baseline ../updater-candidate --output timing.json
```
