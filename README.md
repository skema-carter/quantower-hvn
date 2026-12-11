# HVN Absorption Detector — Task 001: HVN Profile Engine

A Quantower indicator that builds **session** and **rolling** volume profiles from completed 1-minute bars, detects **High Volume Nodes (HVNs)**, merges them into zones, and draws them on the chart. Session zones are blue and rolling zones are purple.

Task 001 covers only the profile engine, HVN detection and visualization. Absorption detection, reversal signals, ML and order execution are out of scope and come in Task 002 and later.

---

## 1. Requirements

| Item | Value |
|---|---|
| Quantower | v1.147.14 (built and verified against `C:\Quantower\TradingPlatform\v1.147.14\bin\TradingPlatform.BusinessLayer.dll`) |
| Target framework | `net10.0-windows`. Quantower 1.147 runs on .NET 10, and its API assembly targets `.NETCoreApp v10.0` |
| SDK to build | **.NET 10 SDK** |
| IDE | **Visual Studio 2026**, or the `dotnet` CLI. Visual Studio 2022 cannot target .NET 10, so it cannot build this project as configured |
| Data | A connection that provides **tick history / volume analysis** for CME futures (e.g. ES) |

> Note: this machine currently has only the .NET runtimes (no SDK) and VS 2019 Build Tools. The code was compiled and tested with Roslyn `csc` against the installed .NET 10 runtime assemblies and Quantower's DLL. Install the .NET 10 SDK to use the normal build below.

## 2. Build and install

```powershell
# from the repository root
dotnet build HVNAbsorptionDetector\HVNAbsorptionDetector.csproj -c Release
dotnet test  HVNAbsorptionDetector\Tests\HVNAbsorptionDetector.Tests.csproj
```

- The build writes `HVNAbsorptionDetector.dll` directly to `C:\Quantower\Settings\Scripts\Indicators\HVNAbsorptionDetector\`. This is the folder Quantower loads custom indicators from.
- If Quantower is installed elsewhere or upgraded, run `dotnet build ... -p:QuantowerPath=D:\Quantower -p:QuantowerVersion=v1.148.0`.
- `TradingPlatform.BusinessLayer.dll` is referenced with `Private=false`, so it is **not** copied next to the indicator.

**In Quantower:** restart Quantower, or wait for it to pick up the new script. Open a chart for **ES** (front month) on **1 minute** and choose *Indicators → search "HVN Absorption Detector"*. The indicator turns on volume analysis (price levels) for the chart history itself. The status line shows `loading volume analysis… N%` until the data is ready.

**Uninstall:** delete `C:\Quantower\Settings\Scripts\Indicators\HVNAbsorptionDetector\`.

## 3. Configuration

| Setting | Default | Meaning |
|---|---|---|
| Session profile: enabled | on | Build the session profile and session HVNs. |
| Session template | Auto | Auto maps the symbol root: ES/NQ/YM/RTY → CME Globex equity index, GC/SI/HG… → CME Globex metals. Both run **18:00–17:00 New York**. Other options: *US equity RTH 09:30–16:00 ET* and *Custom*. |
| Session start / end HHMM | 1800 / 1700 | Used only with the *Custom* template. If start > end, the session crosses midnight. If start = end, the session is 24 h. The end time is exclusive. |
| Session time zone | New York | Time zone for the Custom start/end times (New York, Chicago or UTC). It is DST-aware. |
| Rolling profile: enabled | on | Build the rolling profile and rolling HVNs. |
| Rolling lookback | 200 | Number of completed bars in the rolling window. |
| Smoothing method | Triangular | Triangular, Box or None (see §4). |
| Smoothing radius (ticks) | 3 | Kernel half-width. |
| Relative volume threshold | 1.5 | Minimum `PeakVolume / LocalAverageVolume`. |
| Minimum prominence | 0.30 | Minimum `(Peak − Surrounding) / max(Surrounding, ε)`. |
| Zone merge distance (ticks) | 2 | Zones separated by at most this many empty ticks are merged. |
| Minimum zone width (ticks) | 1 | Narrower zones are widened to this width. |
| Local window half-width (ticks) | 20 | Neighbourhood for the local average and the surrounding volume. |
| Zone boundary level | 0.5 | Zone edge at `Surrounding + f·(Peak − Surrounding)`. The default 0.5 gives the half-prominence width. |
| Confirmation bars | 3 | Number of consecutive completed-bar snapshots a zone needs before it becomes **established**. |
| Retirement bars | 3 | Number of consecutive snapshots a zone can be missing before it is retired. |
| Maximum displayed zones | 12 | Cap on drawn zones. Active zones come first, then the strongest, then the most recently retired. |
| Show candidate zones | off | Also draw unconfirmed zones (dashed, faint). |
| Show retired zones | on | Draw zones that are no longer active (dotted, faded), from establishment to retirement. |
| Show zone labels | on | Label at the right end: `S/R peak RV x P y`. |
| Show status / data capability | on | Status lines at the top-left: bar count, zone counts, session template, data-capability warnings. |

Hard-coded, documented defaults that are not exposed in the UI: volume epsilon ε = 1 contract, and 500 retired zones kept per source.

## 4. HVN detection methodology

Every completed bar goes through the same steps:

1. **Tick normalization.** Each price level of the bar is mapped to `tick = round(price / tickSize)`, rounding half away from zero. All matching uses these integers, never floating-point price equality. Levels that land on the same tick are summed. Off-grid prices are counted and reported.
2. **Profiles.** The session profile adds the bar if its open time falls inside the session, and resets when the session changes. The rolling profile adds the bar and subtracts the exact contributions of any bar that has fallen outside the lookback. Levels that reach zero are deleted. Both profiles keep Total / Buy / Sell / Delta for each tick.
3. **Dense distribution.** The profile is copied into a gap-filled array from its lowest to its highest tick. The bin size is the GCD of the level spacing, which is 1 tick for tick-level volume analysis. Tick parameters are converted to bins when the provider's levels are coarser.
4. **Smoothing.** `s[i] = Σ w(k)·raw[i+k] / Σ w(k)`, for `k ∈ [−r, r]`, using only bins inside the profile, so the kernel is re-normalized at the edges.
   - Triangular: `w(k) = r + 1 − |k|`
   - Box: `w = 1`
   - None: `s = raw`
5. **Local maxima.** A peak is a maximal run of equal `s` (relative tolerance 1e‑9) whose neighbours on both sides are strictly lower. A profile edge counts as lower. A run that covers the whole profile (a flat distribution) is not a peak.
   - **Flat tops / equal neighbours:** inside a plateau, the peak is the bin with the highest raw volume. Ties go to the bin closest to the plateau centre, then to the lower price. This makes the result deterministic.
6. **Relative volume.** `LocalAverageVolume = mean(s[p−W … p+W])`. The window is truncated at the edges and includes the peak. `RelativeVolume = s[p] / max(LocalAverageVolume, ε)`.
7. **Prominence.** Walk away from the peak on each side for at most W bins, stopping before the first bin higher than `s[p]`. The minimum `s` seen on that side is the side's base. `SurroundingVolume = max(leftBase, rightBase)`, which is the key col; if only one side exists, its base is used. `Prominence = (s[p] − Surrounding) / max(Surrounding, ε)`.
8. **Reject** a peak unless `RelativeVolume ≥ threshold` **and** `Prominence ≥ minimum`.
9. **Zone boundaries.** `level = Surrounding + f·(s[p] − Surrounding)`. Extend from the peak while `s ≥ level` and `s` is not rising again, so the zone stops at valleys. Then widen to the minimum width toward the higher neighbour (on a tie, the side nearer the peak, then the lower price).
10. **Merge.** Sort zones by price. Merge consecutive zones when `gap = next.lower − current.upper − 1 ≤ mergeDistance`. Adjacent and overlapping zones always merge, and merging is transitive. The merged range is `[min lower, max upper]`. RV and prominence come from the dominant constituent (highest smoothed peak).
11. **Peak price** of a zone is the level with the highest **raw** volume inside it. Ties go to the level nearest the dominant peak, then to the lower price.
12. **Rank.** `Strength = RelativeVolume × (1 + ln(1 + Prominence))`. The log damps very large prominences at volume gaps. Ties are broken by higher total volume, then lower price. Rank 1 is the strongest zone.

The session **POC** is the level with the highest total volume. Ties go to the level nearest the middle of the range, then to the lower price.

## 5. Established-HVN protection (no look-ahead)

- Only **completed** bars are used. The indicator reads history from offset 1 (from the end) and never reads the developing bar at offset 0. `NewTick` updates are ignored.
- Bars must arrive in strict chronological order. The engines, the pipeline and the tracker all reject older or repeated bars.
- Historical bars are replayed through `HVNPipeline.ProcessCompletedBar` one at a time. This is the same call live bars use, so history and live follow identical rules.
- `CreatedAt`, `LastUpdatedAt` and `EstablishedAt` are **bar close times**. A zone is established only after `ConfirmationBars` consecutive detections, and `EstablishedAt` is the close of the confirming bar. It never depends on a later bar. On the chart, a zone is drawn starting at `EstablishedAt`.
- `HVNZone` is an immutable record: each update creates a new instance, so a snapshot that has been handed out never changes.
- **Interaction groundwork (Task 002):**
  - `HVNZoneTracker.BeginInteraction(id, t)` only works if the zone `IsEstablishedAsOf(t)`. It returns a frozen `ZoneSnapshot` and locks the zone.
  - While locked, new detections are parked and session resets are deferred. The tracker never changes the zone's boundaries.
  - `EndInteraction` applies the parked update.
- Tests prove this, including a **prefix-replay test**: the zone state after bar *k* is identical whether the engine saw bars 0…k or the whole series.

## 6. Data capabilities and provider dependencies

The indicator measures what the provider actually delivers. It reports the result on the chart status line and in the Quantower log (Event log, level *System*):

- **Bid/ask (aggressor) volume.** Coverage = (Buy + Sell) / Total.
  - ≥ 95 % → *AVAILABLE*
  - < 1 % → *NOT AVAILABLE*: HVNs use total volume only, and Buy/Sell/Delta are zero.
  - Anything in between → *PARTIAL*

  Quantower's own `VolumeAnalysisData.Calculate` adds trades with `AggressorFlag.None` to Volume but not to Buy/Sell (verified), so unclassified history is detectable.
- Bars with no volume analysis data are skipped and counted. The newest completed bar is retried once before it is skipped.
- Off-grid price levels are rounded and counted. A level step coarser than 1 tick is reported.
- The status line also shows the symbol's volume type (contracts vs ticks), the provider's `VolumeAnalysisAvailability`, and `ServerSideTickDirectionAvailable`.

## 7. Known limitations

- **Not yet visually verified in a running Quantower.** The project compiles against the installed API with no errors or warnings. A smoke test also ran the built DLL against real Quantower types: Quantower generated all 22 settings, and real `VolumeAnalysisData` converted correctly. Rendering and live updating still need the manual test in §8.
- Historical buy/sell classification depends on the connection's tick history. Some feeds infer it or do not supply it.
- The session schedule is a daily time window. Exchange holidays and early closes are not modelled: those sessions simply contain fewer bars. Weekend gaps are handled naturally.
- The last completed bar of a closed market is only included once the next bar exists, because offset 0 is always treated as developing.
- A full replay runs after volume analysis has loaded. Long histories (many days of 1-minute bars) take proportionally longer the first time.
- `OnBackGround = true` asks Quantower to paint the zones behind the candles, and the fills are translucent. Labels are drawn at the right end of each zone and can overlap the newest bars when the chart has no right margin.
- Tooltips depend on the chart repainting when the mouse moves.
- Settings changes re-initialize the indicator and replay the full history.

## 8. Manual test procedure (ES)

1. Build (§2) and confirm the DLL exists in `C:\Quantower\Settings\Scripts\Indicators\HVNAbsorptionDetector\`.
2. Open an ES front-month chart, 1-minute, with at least 2–3 days of history, and add the indicator.
3. Wait for the status line to change from `loading volume analysis… N%` to `HVN | N completed bars | Session yyyy-mm-dd: k HVN | Rolling 200: m HVN`.
4. **Data capability.** Read the aggressor line and any `!` warnings, and check the Event log for `[HVN Absorption Detector]` entries. Record whether bid/ask volume is AVAILABLE, PARTIAL or NOT AVAILABLE for the connection.
5. **Zones.**
   - Blue boxes are session zones and purple boxes are rolling zones. The dashed line in each box is the peak price.
   - Stronger zones are more opaque, and the top-3 active zones have thicker borders.
   - Compare with Quantower's built-in Volume Profile (session) for the same day: the major HVNs should line up with blue zones.
6. **Tooltip.** Hover a zone. Check the Id (`S-…`/`R-…`), source, range, peak, RV, prominence, and Created/Established times.
7. **Look-ahead.** Scroll back. Each zone's left edge must sit at or after its *Established* time and never before it. Session zones from the previous day must end at 18:00 ET.
8. **Session reset.** Around 17:00–18:00 ET, the old session's zones stop and new blue zones appear only after enough bars of the new session.
9. **Live.** Leave the chart running for ~10 minutes. The bar count increases by one per minute, and no zone changes on ticks.
10. **Settings.** Change one setting at a time and confirm the effect:
    - Disable session → blue zones disappear.
    - Disable rolling → purple zones disappear.
    - Maximum displayed zones 3 → at most 3 boxes.
    - RV threshold 3.0 → fewer zones.
    - Merge distance 0 vs 6 → more vs fewer, wider zones.
    - Show candidate zones → dashed boxes appear.
    - Template *US equity RTH* → session zones only from 09:30 ET.

## 9. Project layout

```
HVNAbsorptionDetector.sln
HVNAbsorptionDetector/
  HVNAbsorptionDetector.csproj      Quantower indicator (net10.0-windows)
  Indicators/HVNAbsorptionIndicator.cs   Quantower integration: IVolumeAnalysisIndicator, inputs, feed, painting
  Data/            TickNormalizer, ProfileBarData, VolumeProfileEngine (+ Session/Rolling engines)
  Models/          HVNZone, VolumeProfile, VolumeDistribution, ProfileType, DataCapabilityReport
  Detection/       HVNDetector, HVNZoneMerger, HVNZoneTracker, HVNPipeline, DetectionTypes
  Configuration/   HVNSettings, SessionDefinition (schedule + ES/NQ/GC templates)
  Visualization/   HVNZoneRenderer (GDI+/Quantower), ZoneDisplaySelector (pure)
  Tests/           xUnit tests (pure code only; no Quantower needed)
```

Everything outside `Indicators/` and `Visualization/HVNZoneRenderer.cs` is plain C# with no Quantower or System.Drawing dependency, so it can be reused or ported, for example to Python research code.
