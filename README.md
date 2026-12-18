# outerbench User Guide

Creates a test file of the requested size in the **outermost contiguous free area** of a volume, measures sequential read/write speed with unbuffered I/O, and automatically compares the results against a threshold table based on the file's placement on the volume and the RAID0 member disk count.

It is mainly intended to separate "hardware limit of the disk array" from "slowdown caused by file fragmentation" — the test file is physically relocated so it is contiguous, eliminating fragmentation from the measurement.

---

## 1. Files

| File | Description |
|------|-------------|
| `outerbench.exe` | Executable; run directly from an administrator command prompt |
| `OuterBench.cs` | C# source; rebuild with the built-in `csc.exe` |
| `outerbench_thresholds.csv` | 10-segment × 4-mode per-disk threshold table (editable; embedded defaults are used if missing) |
| `README.md` | This document |

Rebuild (no Visual Studio required):

```cmd
c:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe -nologo -optimize+ -out:outerbench.exe OuterBench.cs
```

---

## 2. Prerequisites

- **Administrator privileges are required.** The tool opens a volume handle (`\\.\E:`), reads the volume bitmap (`FSCTL_GET_VOLUME_BITMAP`), and calls the defragmentation API (`FSCTL_MOVE_FILE`). Running without administrator privileges fails immediately.
- **The volume must contain a sufficiently large contiguous free run.** The target area must be a *single* contiguous free run; the tool will not split a file across holes.
- The test file is created at the volume root as `__outerbench_tmp.bin` and deleted on normal exit.
- **`--member-count` defaults to 3**: it converts whole-volume measured speed into speed per disk. If the actual RAID0 array has a different number of member disks (e.g., a 4-disk P720), pass `--member-count 4`; otherwise the qualification thresholds will be wrong.
- Back up important data first if needed: the tool only reads/writes its own temporary file, but moving clusters modifies the volume allocation table.

Open an administrator command prompt:

```cmd
cd /d E:\lancz\tools\outerbench
```

---

## 3. Usage

```
outerbench [<drive> [<sizeGB>]] [options]
```

Running `outerbench.exe` with no arguments uses the defaults `E: 1`.

| Argument / Option | Description |
|-------------------|-------------|
| `<drive>` | `E:` or `E:\` — both forms accepted; default `E:` |
| `<sizeGB>` | Test file size in GB; decimals allowed (e.g. `5`, `2.5`); default `1` |
| `--max-lcn N` | Only accept free runs whose start lies within the first **N%** of the volume; default **95** (note: this is a percentage, not an LCN) |
| `--lcn HEX` | Force the target start LCN (hexadecimal), skipping automatic search |
| `--member-count N` | RAID0 member disk count used to convert whole-volume speed to speed per disk; default **3** |
| `--runs N` | Measurement runs per test; default **5** (one warm-up run is discarded; when N≥3 the highest and lowest values are dropped before averaging) |
| `--thresholds F` | Threshold CSV file; defaults to `outerbench_thresholds.csv` beside the executable, falling back to the embedded table if absent |
| `--sweep` | Measure at every `--step`% position of the volume, relocating the test file to the nearest free run each time and printing a summary table |
| `--step N` | Sweep interval in percent; default **10** (positions 10, 20, …, 90) |
| `--scan` | Report free-space layout only, **write nothing** |
| `--keep` | Keep the test file after testing |
| `--help`, `-h` | Show usage and exit 0 |
| `--version`, `-v` | Print version tag (e.g. `v1.0.0`) and exit 0; also embedded in the exe version resource and written to the result log header |

All console output is mirrored to `result\<yyyyMMdd-HHmmss>_outerbench_<drive>_<sizeGB>[_sweep|_scan].txt` beside the executable (the `result` directory is created automatically; a `_2`, `_3`… suffix is added if two runs start in the same second). Invalid arguments do not create a log file.

Exit codes:

| Exit code | Meaning |
|-----------|---------|
| 0 | PASS (`--scan` and help also return 0) |
| 1 | FAIL (at least one test mode is below threshold) |
| 2 | INCONCLUSIVE / error (non-contiguous file, no placement, measurement failure, invalid argument or threshold file, etc.) |

### Examples

```cmd
:: Create a 1 GB file in the outermost contiguous free area and delete it after testing
outerbench E: 1

:: Widen the search to the whole volume
outerbench E: 1 --max-lcn 100

:: 4-disk RAID0: specify member count
outerbench E: 1 --member-count 4

:: Inspect free-space layout only; no writes (does not modify any data)
outerbench E: 1 --scan

:: Force a specific start LCN (e.g., a known outer-track location)
outerbench E: 1 --lcn 1479662b

:: Use a custom threshold file and run each test 3 times
outerbench E: 1 --runs 3 --thresholds my_thresholds.csv

:: Sweep the whole volume at 10% intervals (10%, 20%, ..., 90%)
outerbench E: 1 --sweep

:: Sweep at a custom interval (e.g. 5%: 5%, 10%, ..., 95%)
outerbench E: 1 --sweep --step 5

:: Keep the test file for independent verification
outerbench E: 5 --max-lcn 100 --keep
```

---

## 4. Workflow

1. **Query volume information**: cluster size, total capacity, free space.
2. **Scan the bitmap**: read the volume bitmap in chunks from LCN 0 and find the first contiguous free run of at least the requested size whose start lies within the first `--max-lcn`% of the volume.
   - In `--scan` mode the tool prints the free runs found and exits at this step.
3. **Create the test file**: create a file of the requested size at the volume root.
4. **Move extents physically**: use `FSCTL_MOVE_FILE` to relocate every cluster of the file to the target free area.
5. **Verify contiguity**: enumerate the file extents again and verify that each extent's LCN is contiguous with the previous one starting from the actual first LCN (a single extent counts as physically contiguous).
6. **Measure speed** (1 MB blocks, unbuffered I/O; one discarded warm-up run plus `--runs` measured runs per test):
   - `WRITE streams qd=1`: single-thread, single-handle sequential write with `WRITE_THROUGH`
   - `WRITE contig qd=8`: single-handle overlapped I/O with 8 in-flight writes at consecutive offsets, `WRITE_THROUGH`
   - `READ qd=1`: single overlapping read request
   - `READ qd=8`: 8 in-flight overlapping reads at consecutive offsets
   - (The source retains an 8-thread × 8-handle multi-stream write test, currently commented out and not part of qualification.)
7. **Qualification**: map the placement percentage to the 10-segment threshold table, divide each measured speed by `--member-count` to get speed per disk, compare each mode against its threshold, and print `PASS` / `FAIL` / `INCONCLUSIVE`.
8. **Cleanup**: delete the test file (kept with `--keep`).

Before the read tests the tool sleeps for 2 seconds so written data finishes flushing and does not interfere with read results.

---

## 5. Output Reference

```
Volume E:  cluster=16,384 B  total=45.60 TB  free=22.33 TB
Requested 1 GB = 65,536 clusters (outer limit: first 95% of volume)

  [bitmap] 331.8 MB total, reading 4.0 MB per chunk
Largest free runs found (up to 12):
  LCN 0x001481CFE8        1.0 GB  at  12.36% of volume

Test file: E:\__outerbench_tmp.bin  1,024 MB
Placement: LCN 0x1481D018  (12.36% of volume)  extents 1 -> 1  physically contiguous: True
  note: file was not moved to target LCN 0x1481CFE8; using actual placement.

Write (unbuffered, write-through):
  WRITE streams  1MB block, qd=1      650.8 MB/s
  WRITE contig   1MB block, qd=8      681.3 MB/s
Read (unbuffered, overlapped):
  READ           1MB block, qd=1      697.4 MB/s
  READ           1MB block, qd=8      709.1 MB/s

Qualification: segment 10-20%  member-count=3
  WRITE streams qd=1     216.9 MB/s/disk (raw    650.8)  >=  190.0  PASS
  WRITE contig qd=8      227.1 MB/s/disk (raw    681.3)  >=  195.0  PASS
  READ qd=1              232.5 MB/s/disk (raw    697.4)  >=  205.0  PASS
  READ qd=8              236.4 MB/s/disk (raw    709.1)  >=  205.0  PASS
Result: PASS
Test file deleted.
```

| Field | Meaning |
|-------|---------|
| `cluster` | Volume cluster size (16 KB on E:) |
| `Requested ... clusters` | Requested size converted to clusters, and the `--max-lcn` upper limit percentage |
| `Largest free runs` | First 12 free runs ≥1 GB encountered during the scan and their positions (not the 12 largest on the volume) |
| `Placement` | Actual **start LCN** of the test file and its position on the volume |
| `extents x -> y` | x extents before relocation, y after |
| `physically contiguous` | All extents are consecutive from the actual start LCN; `False` yields INCONCLUSIVE |
| `note: file was not moved to target LCN` | Shown when relocation failed but the file itself is still contiguous (e.g., single extent); qualification uses the actual placement |
| `WRITE streams` | Single-stream sequential write (qd=1) |
| `WRITE contig` | Single-handle overlapped I/O, 8 in-flight writes at consecutive offsets (qd=8) |
| `READ` | Overlapped reads, qd=1 or qd=8 |
| `Qualification` | Segment containing the placement and the member count used; the 80–90% and 90–100% segments are marked `extrapolated threshold` |
| `MB/s/disk (raw ...)` | Whole-volume speed divided by `--member-count`, with the raw whole-volume speed in parentheses |
| `Result` | PASS / FAIL / INCONCLUSIVE; also reflected in the process exit code |

### Important Notes

- **`at NN%` is the placement position**: on HDDs, outer tracks (small percentages) are faster and inner tracks (large percentages) are slower. Always record this value when comparing results over time; otherwise radial slowdown can be misread as a performance anomaly.
- **`physically contiguous: False`** results in `INCONCLUSIVE`; investigate placement or re-test rather than trusting the numbers.
- **More than one extent is fine**: as long as each extent's LCN is contiguous with the previous one, the file is physically contiguous. NTFS MFT record limits may split a large file into multiple runs without affecting sequential performance.
- **Units**: output is labeled MB/s but computed using 1048576 (i.e., MiB/s); the threshold table uses the same units, so compare directly. When comparing with decimal MB/s tools (such as CrystalDiskMark), multiply by 1.048576.

---

## 6. Automatic Qualification and Threshold Table

### Rules

- Placement is divided into ten 10% segments: 0–10%, 10–20%, …, 90–100%. A boundary belongs to the higher segment (e.g., 10.00% belongs to 10–20%).
- Look up thresholds for the four modes in the segment row and compute:

```
speed_per_disk = whole-volume measured speed / --member-count (default 3)
PASS requires: all four modes satisfy speed_per_disk >= threshold
```

- If any mode fails → `FAIL` (exit code 1); if the file is non-contiguous, has no placement, or measurement fails → `INCONCLUSIVE` (exit code 2).
- The 80–90% and 90–100% rows are based on measurements at the 80%, 90% and 95% positions (with the usual note in the output), and inner-track data should be collected before relying on them.
- Thresholds retain about 10% margin over the measured baseline (threshold = measured per-disk speed × 0.9, rounded down to a multiple of 5) and are evaluated at each segment's innermost boundary, so every position in a segment has at least 10% margin.

### Default Threshold Table (per disk, MB/s)

| Position segment | Write qd1 | Write contig qd8 | Read qd1 | Read qd8 |
|---|---|---|---|---|
| 0–10% | 195 | 205 | 210 | 215 |
| 10–20% | 190 | 195 | 205 | 205 |
| 20–30% | 180 | 190 | 195 | 200 |
| 30–40% | 175 | 180 | 185 | 190 |
| 40–50% | 165 | 170 | 180 | 180 |
| 50–60% | 160 | 165 | 170 | 170 |
| 60–70% | 145 | 155 | 160 | 160 |
| 70–80% | 140 | 140 | 150 | 145 |
| 80–90% | 115 | 115 | 125 | 125 |
| 90–100% | 105 | 105 | 115 | 115 |

Whole-volume threshold = table value × `--member-count`.

### Custom Threshold File

`outerbench_thresholds.csv` format (10 data rows; `#` comment lines allowed):

```csv
seg_max_pct,write_qd1,write_contig_qd8,read_qd1,read_qd8
10,195,205,210,215
20,190,195,205,205
30,180,190,195,200
40,175,180,185,190
50,165,170,180,180
60,160,165,170,170
70,145,155,160,160
80,140,140,150,145
90,115,115,125,125
100,105,105,115,115
```

- Must contain exactly 10 rows; `seg_max_pct` must be increasing and the last row must be 100.
- By default the file `outerbench_thresholds.csv` beside the executable is loaded; if the file is missing or malformed, the tool warns and falls back to the embedded defaults.
- When `--thresholds F` is explicitly specified and loading fails, the tool reports an error and exits with code 2.

---

## 7. Reference Measurements (local E: volume, 45.60 TB, 3×16 TB RAID0, 1 GB file)

| Placement | Write qd1 | Write contig qd8 | Read qd1 | Read qd8 |
|---|---|---|---|---|
| 12.36% | 650.8 | 681.3 | 697.4 | 709.1 |
| 44.08% | 572.0 | 589.2 | 620.6 | 634.0 |
| 51.72% | 543.0 | 542.0 | 573.5 | 578.1 |
| 75.00% | 499.4 | 500.3 | 528.6 | 538.4 |

Speeds decline as placement moves toward the inner tracks. On the same disk, a fragmented file can read 3–5× slower than a contiguous file sequentially, which is why this tool forces physical relocation into a contiguous run.

---

## 8. FAQ

**Q: `No free run of N GB found within the first 95% of the volume`**

There is no contiguous free run large enough in the first 95% of the volume. Two options:

```cmd
:: 1. Widen the search to the whole volume
outerbench E: 5 --max-lcn 100

:: 2. Delete/move a dataset in the outer area to free space, then re-run
outerbench E: 5
```

Note: **deleting files in the outer area alone may not be enough** — NTFS does not automatically place new files at low LCN. The tool's `FSCTL_MOVE_FILE` relocation step exists precisely for this: as long as a large enough contiguous free run exists in the outer area, it can move the file there.

**Q: `FSCTL_GET_VOLUME_BITMAP failed`**

Not running as administrator, or the volume is not NTFS.

**Q: `move ... failed: 5` (access denied)**

Insufficient volume or file handle permissions; run as administrator. If the output also shows `extents 1 -> 1` and `physically contiguous: True`, the file itself is physically contiguous and qualification proceeds using the actual placement; if `physically contiguous: False`, the result is `INCONCLUSIVE` and the cause must be resolved and re-tested.

**Q: `move ... failed: <other error code>`**

The target area is in use by another process. Close programs writing to E: (backup, antivirus, indexing services, etc.) and retry.

**Q: Result is `FAIL` or `INCONCLUSIVE`**

- `FAIL`: review the failing mode's measured value and threshold; first verify the placement (`at NN%`) and that `--member-count` is correct (3 for a 3-disk array, 4 for a 4-disk array).
- `INCONCLUSIVE`: check whether `physically contiguous: False`, whether a sufficiently large contiguous free run exists, or whether measurement failed; retry with more `--runs` if needed.
- The 80–100% thresholds are extrapolated; results in those segments are for reference only.

**Q: Measured speed is much slower than expected**

Check `at NN%` in the output first:
- If the position is beyond 40%, slower speed is normal (inner tracks).
- If `physically contiguous: True`, the file is in an outer position, and speed is still low, inspect the array state (e.g., whether the controller is rebuilding/verifying) and background load.

**Q: I want to measure "everyday experience" rather than the "hardware limit"**

This tool makes the file contiguous and measures the **hardware limit**. To measure real-world behavior, test an ordinary in-use file directly (without this tool), or inspect its fragmentation with `fsutil file queryextents <file>`.

---

## 9. Related Commands

Useful for classifying issues alongside this tool:

```cmd
:: Show a file's physical layout (fewer extents is better; 1–2 extents is contiguous)
fsutil file queryextents "E:\some_large_file"

:: Show volume fragmentation statistics (note: files >64 MB are excluded, which can understate the problem)
defrag E: /A /V

:: Consolidate free space (administrator; may take hours to days)
defrag E: /X /V
```

Rule: if `queryextents` returns a single line whose length equals the file's total cluster count, the file is physically contiguous.
