"""Compare two Updater checkouts with the benchmark from this directory."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import random
import shutil
import statistics
import struct
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
BLOCK = 128 * 1024
BLOCKS = 384
EXPECTED_SHA256 = "0D424979EE09D3BE6068E8B1DF05DF67F5AFED2AB9D38997600696037699119F"


def write_inputs(folder):
    # One resource in an uncompressed UnityFS v8 container. The publisher repacks
    # this into the compressed stock bundle before either revision is timed.
    length = BLOCK * BLOCKS
    info = (bytes(16) + struct.pack(">I", BLOCKS) + struct.pack(">IIH", BLOCK, BLOCK, 0) * BLOCKS
            + struct.pack(">IqqI", 1, 0, length, 0) + b"resource.resS\0")
    prefix = b"UnityFS\0" + struct.pack(">I", 8) + b"5.x.x\x002022.3.5f1\0"
    header_size = (len(prefix) + 20 + 15) // 16 * 16
    data_offset = header_size + (len(info) + 15) // 16 * 16
    header = prefix + struct.pack(">qIII", data_offset + length, len(info), len(info), 0x240)
    metadata = (header.ljust(header_size, b"\0") + info).ljust(data_offset, b"\0")
    rng = random.Random(178)
    patches = random.Random(179)
    with (folder / "original.bundle").open("wb") as stock, (folder / "modified.bundle").open("wb") as target:
        stock.write(metadata)
        target.write(metadata)
        for i in range(BLOCKS):
            # Each block has an incompressible half and nearby repeated data.
            tile = rng.randbytes(BLOCK // 4)
            block = tile * 3 + rng.randbytes(BLOCK // 4)
            stock.write(block)
            target.write(patches.randbytes(8192) + block[8192:] if i % 11 == 0 else block)


def build(label, checkout, temporary):
    if not (checkout / "src/Ksp2Redux.Tools.BundleConversion").is_dir():
        raise ValueError(f"{label} checkout lacks the Omni bundle converter: {checkout}")
    project = temporary / label
    project.mkdir()
    for name in ("Benchmark.csproj", "Program.cs"):
        shutil.copyfile(HERE / name, project / name)
    subprocess.run(["dotnet", "build", str(project / "Benchmark.csproj"), "-c", "Release",
                    f"-p:OmniToolsRoot={checkout}", "-o", str(project / "bin")], cwd=checkout, check=True)
    return project / "bin" / "Benchmark.dll"


def git_sha(checkout):
    return subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=checkout, text=True).strip()


def compare(baseline, candidate):
    with tempfile.TemporaryDirectory() as temporary:
        scratch = Path(temporary)
        programs = {label: build(label, checkout, scratch) for label, checkout in
                    (("baseline", baseline), ("candidate", candidate))}
        write_inputs(scratch)
        subprocess.run(["dotnet", programs["baseline"], "prepare"], cwd=scratch, check=True)
        with (scratch / "expected.bundle").open("rb") as expected:
            digest = hashlib.file_digest(expected, "sha256").hexdigest().upper()
        if digest != EXPECTED_SHA256:
            raise ValueError(f"Published fixture differs from the reference bundle: {digest}")
        with (scratch / "recipe.json").open("rb") as recipe:
            recipe_digest = hashlib.file_digest(recipe, "sha256").hexdigest()
        samples = {label: [] for label in programs}
        for pair in range(4):
            order = list(programs) if pair % 2 == 0 else reversed(programs)
            for label in order:
                output = subprocess.check_output(["dotnet", programs[label], "measure"], cwd=scratch, text=True)
                measurement = json.loads(output)
                if measurement["sha256"] != digest:
                    raise ValueError(f"{label} produced incorrect bundle bytes")
                samples[label].append(measurement["seconds"])
                print(f"{label} sample {pair + 1}: {measurement['seconds']:.3f} s", flush=True)
        return {"samples_seconds": samples, "target_sha256": digest, "recipe_sha256": recipe_digest,
                "literal_bytes": (scratch / "literals.bin").stat().st_size}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("candidate", type=Path)
    parser.add_argument("--output", type=Path, default=Path("omni-install-timing.json"))
    args = parser.parse_args()
    baseline, candidate = args.baseline.resolve(), args.candidate.resolve()
    result = compare(baseline, candidate)
    medians = {key: statistics.median(times) for key, times in result["samples_seconds"].items()}
    delta = medians["candidate"] - medians["baseline"]
    change = delta / medians["baseline"]
    warning = change >= 0.20 and delta >= 0.1
    result.update(baseline=git_sha(baseline), candidate=git_sha(candidate), system=platform.system(),
                  architecture=platform.machine(), median_seconds=medians, change_fraction=change,
                  regression_warning=warning, bundle_logical_bytes=BLOCK * BLOCKS, bundles_per_sample=4)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    summary = (f"### Omni bundle reconstruction on {result['system']} ({result['architecture']})\n\n"
               f"| Revision | Median of four |\n|---|---:|\n"
               f"| Baseline `{result['baseline'][:10]}` | {medians['baseline']:.3f} s |\n"
               f"| Candidate `{result['candidate'][:10]}` | {medians['candidate']:.3f} s |\n\n"
               f"Candidate elapsed time changed by **{change:+.1%}**.\n")
    print(summary)
    if "GITHUB_STEP_SUMMARY" in os.environ:
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as report:
            report.write(summary)
    if warning:
        print(f"::warning::Omni bundle reconstruction took {change:.1%} longer ({delta:.3f} s).")


if __name__ == "__main__":
    main()
