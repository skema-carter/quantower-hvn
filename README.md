# HVN Absorption Detector

A Quantower indicator for CME futures (ES first). It is built in milestones:

| Task | Scope | Status |
|---|---|---|
| **001 — HVN profile engine** | Builds **session** and **rolling** volume profiles from completed 1-minute bars, detects **High Volume Nodes (HVNs)**, merges them into zones and draws them. Session zones are blue, rolling zones purple. | Done; visually verified 2026-12-11 |
| **002 — Live bid/ask trade processing** | Receives individual live trades (`Symbol.NewLast`), normalizes them, queues them thread-safely, removes duplicates and aggregates buy/sell/unknown volume and delta per price and over rolling 1/5/15/30/60 s windows. Reports live data quality. | Done; live-tested on ES 2026-12-12 (live bid/ask AVAILABLE) |
| **003 — HVN absorption detection engine** | Detects **inferred absorption** when price revisits an established HVN zone. It raises early **absorption candidates** (bullish or bearish) and then **confirmed rejections** in a separate confirmation stage, under a deterministic per-interaction state machine (§15). | Done; live-tested on ES 2026-12-16 to 18 and NQ 2026-12-21 to 22 (§15.13). Thresholds still being calibrated |
| **Large-trade bubbles + absorption markers** | Draws large aggressive live trades as bubbles at their time and price, and absorption candidates/confirmations as markers (§16). | Done; working live on ES and NQ (§16) |

**Current release: v1.0.0.** To install it on a trading PC without building anything, see §2.1.

Out of scope everywhere so far: alerts and notifications, ML, order execution, position sizing. Level 2 (market depth) comes in a later milestone.

> **Inferred, not observed.** The Task 003 engine sees executed trades only, through the Task 002 pipeline. It infers that resting liquidity *absorbed* aggressive orders when heavy one-sided aggression makes little price progress. It does **not** observe passive orders, the order book, icebergs or liquidity replenishment.

---

## 1. Requirements

| Item | Value |
|---|---|
| Quantower | v1.147.17 since 2026-12-22 (Quantower updated itself and removed v1.147.14; everything was rebuilt and re-verified against `C:\Quantower\TradingPlatform\v1.147.17\bin\TradingPlatform.BusinessLayer.dll`). Earlier tasks were verified on v1.147.14. Quantower updates itself; if the build cannot find the DLL, pass `-p:QuantowerVersion=<folder name>`. |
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

### 2.1 Install on a trading PC (no build needed)

Each release on GitHub (*Releases*, on the right of the repository page) has a ready-built `HVNAbsorptionDetector-vX.Y.Z.zip`. Nothing needs to be built on the trading PC. v1.0.0 was built and tested against Quantower v1.147.17; Quantower updates itself, and if a later Quantower version ever fails to load the indicator, a rebuilt release will be needed.

**With the installer (recommended).** Close Quantower, open **PowerShell** and paste these two lines:

```powershell
iwr https://raw.githubusercontent.com/skema-carter/quantower-hvn/master/install.ps1 -OutFile $env:TEMP\hvn-install.ps1 -UseBasicParsing
powershell -ExecutionPolicy Bypass -File $env:TEMP\hvn-install.ps1
```

The installer (`install.ps1` in this repository):

- finds Quantower in `C:\Quantower`, `D:\Quantower` or `%USERPROFILE%\Quantower`; anywhere else, add `-QuantowerPath <folder>`;
- stops if Quantower is still running;
- downloads the latest release, or uses `-Zip <file>` if you already downloaded it;
- backs up an installed copy to `%LOCALAPPDATA%\HVNAbsorptionDetector\backups\<date-time>`, outside the Indicators folder, because Quantower would load a copy left inside it;
- copies the indicator to `<Quantower>\Settings\Scripts\Indicators\HVNAbsorptionDetector\` and prints the installed version.

Run the same two lines again to update to a newer release.

**By hand.** Download the zip from the latest release. Close Quantower. Create `C:\Quantower\Settings\Scripts\Indicators\HVNAbsorptionDetector\` and put `HVNAbsorptionDetector.dll` (and the `.pdb`) from the zip in it.

**First use on the new PC.**

1. Start Quantower and log in to the data connection. Bid/ask (aggressor) data is needed; Rithmic was verified (§12).
2. Open the instrument (NQ front month), a time chart (30 s or 1 min), and add *Indicators → HVN Absorption Detector*.
3. The defaults are the ones used in testing: zone preset, absorption preset and bubble minimum are all automatic from the symbol, rejections are off, and the status is the compact line. Settings saved on another PC's charts do not carry over.
4. Add it **before the open**. Bubbles and absorption come from live trades only, and the engine needs 60 s of trades before it can signal. Changing a setting restarts the counts.
5. To check the build, turn on *Status: show full diagnostics*: the first line starts with `HVN v1.0.0`.

**Session reports.** At the end of a session, turn on *Status: show full diagnostics* (this does not reset anything) and take a screenshot of the chart with the whole status block. The *Absorption*, *Revisits*, *Absorption blocked by* and *Large trades* lines are what calibration needs. Turn diagnostics off again for trading.

## 3. Configuration

| Setting | Default | Meaning |
|---|---|---|
| Session profile: enabled | on | Build the session profile and session HVNs. |
| Session template | Auto | Auto maps the symbol root: ES/NQ/YM/RTY → CME Globex equity index, GC/SI/HG… → CME Globex metals. Both run **18:00–17:00 New York**. Other options: *US equity RTH 09:30–16:00 ET* and *Custom*. |
| Session start / end HHMM | 1800 / 1700 | Used only with the *Custom* template. If start > end, the session crosses midnight. If start = end, the session is 24 h. The end time is exclusive. |
| Session time zone | New York | Time zone for the Custom start/end times (New York, Chicago or UTC). It is DST-aware. |
| Rolling profile: enabled | on | Build the rolling profile and rolling HVNs. |
| Rolling lookback | 200 | Number of completed bars in the rolling window. |
| Zone preset | Auto | Tick-based zone settings per instrument (§16.7). *Auto* picks ES or NQ from the symbol root (ES/MES, NQ/MNQ). Other symbols, and *Custom*, use the inputs marked *Custom preset*. |
| Smoothing method | Triangular | Triangular, Box or None (see §4). |
| Smoothing radius (ticks, Custom preset) | 3 | Kernel half-width. The presets set it to 3 (ES) or 5 (NQ). |
| Relative volume threshold | 1.5 | Minimum `PeakVolume / LocalAverageVolume`. |
| Minimum prominence | 0.30 | Minimum `(Peak − Surrounding) / max(Surrounding, ε)`. |
| Zone merge distance (ticks, Custom preset) | 2 | Zones separated by at most this many empty ticks are merged. Presets: 2 (ES), 4 (NQ). |
| Minimum zone width (ticks) | 1 | Narrower zones are widened to this width. |
| Local window half-width (ticks, Custom preset) | 20 | Neighbourhood for the local average and the surrounding volume. Presets: 20 (ES), 80 (NQ). |
| Zone boundary level | 0.5 | Node edge at `Surrounding + f·(Peak − Surrounding)`. The default 0.5 gives the half-prominence width. With the thin band this sets only the node's extent, which is used to track the zone. |
| Confirmation bars | 3 | Number of consecutive completed-bar snapshots a zone needs before it becomes **established**. |
| Retirement bars | 3 | Number of consecutive snapshots a zone can be missing before it is retired. |
| Zone width | Thin band | *Thin band around the node's peak*: the zone drawn, and used by absorption, is the peak ± the band half-width. *Node shape in the profile*: the zone is the node's extent (the behaviour before 2026-12-21). §16.7. |
| Band half-width (ticks, Custom preset) | 2 | Ticks each side of the peak. Presets: 2 (ES: 5 ticks, 1¼ points) and 3 (NQ: 7 ticks, 1¾ points). |
| Keep zone while relative volume >= (hysteresis) | 1.2 | An **established** zone that no longer passes the relative-volume threshold above stays active while its node still reaches this value (§16.5). Set it equal to the relative volume threshold to turn this off. It is clamped to at most that threshold. |
| Keep zone while prominence >= (hysteresis) | 0.15 | The same for prominence. Clamped to at most the minimum prominence. |
| Maximum displayed zones | 12 | Cap on drawn zones. Only zones inside the visible price and time range count. Among those, active zones come first, then the strongest, then the most recently retired. |
| Show candidate zones | off | Also draw unconfirmed zones (dashed, faint). |
| Show retired zones | on | Draw zones that are no longer active (dotted, faded), from where their volume began to retirement. |
| Show zone labels | on | Label at the right end: `S/R peak volume | share%`. *Volume* is the raw volume inside the zone; *share* is the dominant side's part of its classified (buy + sell) volume, green for buyers and red for sellers. It is left out when the profile has no bid/ask split. RV and prominence are in the tooltip. |
| Show status | on | Status block at the top-left, on a dark panel so bubbles behind it do not hide it. By default it is one absorption line plus anything that is wrong: live feed not receiving, data warnings, errors (§15.9). |
| Status: show full diagnostics | off | Shows every status line instead: bar and zone counts, session template, data capability, live trade counters and order flow (§10.7), and the absorption revisit diagnostics (§15.9). Use it when calibrating. Only works while *Show status* is on. |
| Live trades: enabled | on | Subscribe to `Symbol.NewLast` and run the Task 002 trade pipeline. Off = no subscription at all. |
| Live trade queue capacity | 65 536 | Maximum number of trades waiting between the market-data thread and the indicator update. Trades that arrive when it is full are dropped **and counted** as overflow. |
| Trade ID duplicate history | 50 000 | Number of recent distinct trade ids remembered for duplicate detection. |
| Aggressor AVAILABLE threshold (%) | 95 | Classified share of volume at or above which bid/ask data counts as AVAILABLE. Applies to both the historical and the live status. |
| Aggressor UNAVAILABLE threshold (%) | 1 | Classified share of volume below which bid/ask data counts as UNAVAILABLE. |
| Absorption engine: enabled | on | Run the Task 003 engine on live trades. It needs *Live trades: enabled*. Results appear in one status line (§15.9). |
| Absorption preset | Auto | Thresholds per instrument (§15.6). Auto picks by symbol root: ES/MES, NQ/MNQ, GC/MGC; anything else gets the ES values. |
| Absorption: confirm on completed-bar close | off | Off: a candidate is confirmed by a **trade** at the confirmation distance. On: it is confirmed only by a **completed bar closing** at that distance (§15.5). |
| Absorption: show markers on chart | on | Draw candidates and confirmations as gold triangles (§16.2). Also draws rejection signals as cyan diamonds (§16.6). |
| Rejection signals: enabled | off | Emit a rejection signal when a revisit is pushed back out the side it came from (§16.6). |
| Large trades: show bubbles | on | Draw large aggressive live trades as bubbles (§16.1). |
| Large trade minimum size (contracts, 0 = auto: ES 100, NQ 40) | 0 (auto) | Smallest merged trade drawn as a bubble. 0 picks it from the instrument: ES/MES 100, NQ/MNQ 40, others 25 (§16.8). Any other value is used as is. |
| Large trade merge window (ms) | 5 | Same-side prints at most this far apart are merged into one trade. 0 merges identical timestamps only. |
| Large trade bubble scale | 4.0 | Multiplies every bubble's radius (0.25–10). At 4.0, a trade at the minimum size is 20 px in radius and the largest are capped at 60 px. |

Hard-coded, documented defaults that are not exposed in the UI:
- Volume epsilon ε = 1 contract, and 500 retired zones kept per source.
- Rolling trade windows of 1, 5, 15, 30 and 60 s. They are configurable in `TradeFlowSettings.RollingWindows`, up to 16 windows.
- At most 1 048 576 trades held for window expiry (`MaxWindowEntries`).
- 20 live trades are needed before the live bid/ask status leaves UNKNOWN (`MinimumTradesForStatus`).
- Zero and negative prices are rejected (`AllowNonPositivePrices = false`).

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
13. **Edges (pipeline).** With *Zone width = Thin band*, the zone's edges become `peak ± BandHalfWidthTicks`; otherwise they are the node's extent from step 9. The volume, buy/sell split and volume start are taken over those edges. The node's extent is kept as `NodeLowerTick..NodeUpperTick` and used to match the zone from bar to bar (§16.7).

## 5. Established-HVN protection (no look-ahead)

- Only **completed** bars are used. The indicator reads history from offset 1 (from the end) and never reads the developing bar at offset 0.
- `NewTick` updates do only one thing: drain the live trade queue (Task 002). Bar processing still runs only on `NewBar`/`HistoricalBar` updates, so it does not run on every trade.
- Live trade data **never** changes HVN zones, their boundaries or their lifecycle. It goes into a separate processor.
- Bars must arrive in strict chronological order. The engines, the pipeline and the tracker all reject older or repeated bars.
- Historical bars are replayed through `HVNPipeline.ProcessCompletedBar` one at a time. This is the same call live bars use, so history and live follow identical rules.
- `CreatedAt`, `LastUpdatedAt` and `EstablishedAt` are **bar close times**. A zone is established only after `ConfirmationBars` consecutive detections, and `EstablishedAt` is the close of the confirming bar. It never depends on a later bar. On the chart, a zone is drawn at full strength from `EstablishedAt`. Before that it is drawn lighter, back to `VolumeStartUtc`: the open of the earliest bar in its source profile that traded inside the zone, taken when the zone was first detected. That value comes only from bars up to that point, and is fixed from then on. It is for display only: nothing uses a zone before `EstablishedAt`.
- `HVNZone` is an immutable record: each update creates a new instance, so a snapshot that has been handed out never changes.
- **Interaction groundwork (for Task 003):**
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
- **Historical and live statistics are separate.**
  - `DataCapabilityReport` keeps the bar-level (historical) section described above.
  - It also keeps a live trade-level section (`LiveTradeStatistics`, §10.6).
  - The two are never summed. Historical bar volume and live trade volume overlap in time, because live trades end up inside completed bars, so summing them would double-count.
  - The historical summary line is labelled *Historical bid/ask*, and the live one *Live bid/ask*.

## 7. Known limitations

- **Verification status, Task 001.** The project compiles against the installed API with no errors or warnings, and the unit tests pass. A smoke test ran the built DLL against real Quantower types. The full manual ES procedure in §8 was completed and verified in a running Quantower on 2026-12-11.
- **Verification status, Task 002.**
  - Compiles against Quantower v1.147.14 with 0 errors and 0 warnings.
  - All 126 unit tests pass (52 from Task 001, 74 new).
  - The smoke test fed real Quantower `Last` objects through the indicator's `NewLast` handler, the queue and the processor, and checked the results.
  - **Live test in a running Quantower on ES (2026-12-12), from the §12 procedure:**
    - The indicator received live trades, and the live bid/ask (aggressor) status was **AVAILABLE**: at least 95 % of live volume was classified.
    - After a settings change the live counts restarted from 0 rather than doubling, so there is no duplicate subscription.
    - After the indicator was removed from the chart, the live log lines stopped, so it unsubscribed cleanly.
- **Verification status, Task 003.**
  - Compiles against Quantower v1.147.14 with 0 errors and 0 warnings.
  - All 197 unit tests pass (126 from Tasks 001–002, 71 new).
  - The smoke test ran real Quantower `Last` objects through the indicator's drain path into the absorption engine. The engine received exactly the 4 trades the processor accepted; the duplicate and the invalid trade were excluded.
  - **Not yet tested live** in a running Quantower. The thresholds are uncalibrated starting points (§15.6).
- Live order flow starts when the indicator subscribes. Trades from before the subscription are not in the live aggregates, and historical trade replay is not implemented (§11).
- Live per-price totals are cumulative from subscription (or re-initialization) and are not reset at session boundaries. `TradeStreamProcessor.Reset()` exists for when that is needed.
- Rolling windows follow the **trade clock**: the latest trade timestamp. In a quiet market the windows keep their last state until the next trade or an `AdvanceTime` call. The indicator does not advance the clock from the local PC clock, because the PC clock can drift relative to exchange time.
- Historical buy/sell classification depends on the connection's tick history. Some feeds infer it or do not supply it.
- The session schedule is a daily time window. Exchange holidays and early closes are not modelled: those sessions simply contain fewer bars. Weekend gaps are handled naturally.
- The last completed bar of a closed market is only included once the next bar exists, because offset 0 is always treated as developing.
- A full replay runs after volume analysis has loaded. Long histories (many days of 1-minute bars) take proportionally longer the first time.
- `OnBackGround = true` asks Quantower to paint the zones behind the candles, and the fills are translucent. Labels are drawn at the right end of each zone and can overlap the newest bars when the chart has no right margin.
- Tooltips depend on the chart repainting when the mouse moves.
- Settings changes re-initialize the indicator and replay the full history.

## 8. Manual test procedure (ES) — Task 001

1. Build (§2) and confirm the DLL exists in `C:\Quantower\Settings\Scripts\Indicators\HVNAbsorptionDetector\`.
2. Open an ES front-month chart, 1-minute, with at least 2–3 days of history, and add the indicator.
3. Wait for the status line to change from `loading volume analysis… N%` to `HVN | N completed bars | Session yyyy-mm-dd: k HVN | Rolling 200: m HVN`.
4. **Data capability.** Read the aggressor line and any `!` warnings, and check the Event log for `[HVN Absorption Detector]` entries. Record whether bid/ask volume is AVAILABLE, PARTIAL or NOT AVAILABLE for the connection.
5. **Zones.**
   - Blue boxes are session zones and purple boxes are rolling zones. The dashed line in each box is the peak price.
   - Stronger zones are more opaque, and the top-3 active zones have thicker borders.
   - Compare with Quantower's built-in Volume Profile (session) for the same day: the major HVNs should line up with blue zones.
6. **Tooltip.** Hover a zone. Check the Id (`S-…`/`R-…`), source, range, peak, RV, prominence, and Created/Established times.
7. **Look-ahead.** Scroll back. Each zone is drawn **at full strength** only from its *Established* time. The lighter part to its left shows where its volume began (tooltip: *Vol. from*), and it was not usable then. Session zones from the previous day must end at 18:00 ET.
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
install.ps1                         Installer/updater for a trading PC: downloads the latest release (§2.1)
HVNAbsorptionDetector/
  HVNAbsorptionDetector.csproj      Quantower indicator (net10.0-windows)
  Indicators/HVNAbsorptionIndicator.cs   Quantower integration: IVolumeAnalysisIndicator, inputs, feed, painting
  Data/            TickNormalizer, ProfileBarData, VolumeProfileEngine (+ Session/Rolling engines)
                   Task 002: TradePrint (+ factory, AggressorSide), TradeIngestor, TradeEventQueue,
                   TradeDeduplicator, TradeStreamProcessor, OrderFlow (totals, windows, IOrderFlowQuery)
  Models/          HVNZone, VolumeProfile, VolumeDistribution, ProfileType, DataCapabilityReport,
                   LiveTradeStatistics (+ CapabilityThresholds, LiveFeedState)
  Detection/       HVNDetector, HVNZoneMerger, HVNZoneTracker, HVNPipeline, DetectionTypes
  Absorption/      Task 003: AbsorptionEngine (revisits, state machine, data quality), AbsorptionDetector
                   (rules), AbsorptionObservation (bounded per-interaction window), AbsorptionConfirmationEngine,
                   AbsorptionTypes (events, enums)
  Configuration/   HVNSettings, SessionDefinition (schedule + ES/NQ/GC templates), TradeFlowSettings,
                   AbsorptionDetectorSettings (ES/NQ/GC presets)
  Visualization/   HVNZoneRenderer (GDI+/Quantower), ZoneDisplaySelector (pure)
  Tests/           xUnit tests (pure code only; no Quantower needed)
```

Everything outside `Indicators/` and `Visualization/HVNZoneRenderer.cs` is plain C# with no Quantower or System.Drawing dependency, so it can be reused or ported, for example to Python research code.

---

## 10. Live trade processing (Task 002)

### 10.1 Data flow and threads

```
Quantower market-data thread                  Indicator update thread (OnUpdate, every reason incl. NewTick)
---------------------------------             -------------------------------------------------------------
Symbol.NewLast(Symbol, Last)                  DrainLiveTrades()   [under the indicator's existing lock]
  -> OnNewLast                                   TradeEventQueue.Drain (batches of 4096, arrival order)
  -> TradeIngestor.Ingest                        -> TradeStreamProcessor.Process (dedup, totals, per price, windows)
       validate + normalize -> TradePrint        -> LiveTradeStatistics snapshot (immutable, volatile)
       count rejects (Interlocked)
       TradeEventQueue.TryEnqueue (bounded)   Paint thread: reads only immutable snapshots
```

- The callback does no aggregation. It does not touch zones or chart state, and it never throws back into the platform: exceptions are caught and counted.
- The processor is single-threaded. It is used only inside the indicator's existing `sync` lock, the same lock that protects completed-bar processing.
- Each update drains at most one queue's worth of trades (the queue capacity). Trades that arrive during the drain are processed on the next update.
- Chart rendering reads `LiveTradeStatistics` and zone snapshots, which are immutable. Painting never waits for trade processing.

### 10.2 Subscription lifecycle

| Event | Action |
|---|---|
| `OnInit` | First **unsubscribes** any earlier handler, then builds new ingestor and processor objects, then subscribes `Symbol.NewLast`. Re-initialization therefore never leaves two handlers attached. |
| `OnClear` (indicator removed or reloaded; this is the hook the official Quantower examples use to unsubscribe) | Unsubscribes and releases the ingestor. |
| `Dispose` | Unsubscribes again (idempotent) and releases the ingestor. |

The subscribed `Symbol` instance is remembered, so the handler is always removed from the same object it was added to. Level 2 is not subscribed.

### 10.3 Trade model and mapping (`Data/TradePrint.cs`)

`TradePrint` is an immutable **struct**, so queueing and aggregating trades does not allocate one object per trade. Its fields are: `TimestampUtc`, `Price`, `TickIndex`, `Quantity`, `AggressorSide`, `TradeId`, `SymbolId` and `SequenceNumber`. Diagnostic fields: `ProviderFlag`, `ReceivedAtUtc` and `IsOffGrid`.

| Quantower `AggressorFlag` (verified values) | `AggressorSide` |
|---|---|
| `Buy` (1) | `Buy` |
| `Sell` (2) | `Sell` |
| `None` (0) | `Unknown` |
| `NotSet` (3), the platform's default when a provider leaves the flag empty | `Unknown` |
| any other value | `Unknown`, counted as *unrecognised aggressor flag* |

- Aggressor direction is **never** inferred from price or tick direction.
- Unknown trades are kept. They count in total volume, never in buy, sell or delta.
- The indicator maps the flag by name, not by numeric cast.
- **Price:** normalized with the existing `TickNormalizer` (round half away from zero). Off-grid prices are rounded and counted.
- **Rejected and counted per reason:**
  - Price: NaN or ∞, ≤ 0, or too large to index.
  - Quantity: NaN or ∞, or ≤ 0.
  - Timestamp: unset, before 2000-01-01, or more than 1 day ahead of the local receive clock.
- **Trade id:** an empty or whitespace id is treated as *missing*.

### 10.4 Timestamps and time zones

- `TradePrint.TimestampUtc` is the provider's `Last.Time`, and its **tick count is preserved exactly**. Only the `DateTime.Kind` is set to `Utc`. No time-zone shift is ever applied.
- This matches Quantower. Its own `new HistoryItemLast(last)` reads `Last.Time` ticks as UTC whatever their `Kind`. This was verified against v1.147.14 for both `Unspecified` and `Local`. So live trades and Quantower tick history share one clock.
- Timestamps marked `Local` are counted and reported, because they are suspicious.
- Conversion to the chart's time zone happens only for display, as in Task 001.
- `ReceivedAtUtc` is the local PC clock at receipt. It is used only for processing-lag metrics, never for windows.

### 10.5 Queue, duplicates, ordering

- **Queue (`TradeEventQueue`)**
  - A fixed ring buffer, allocated once, guarded by a lock that is held only for a struct copy.
  - Each accepted trade gets the next `SequenceNumber` inside the lock, so sequence order = dequeue order = arrival order.
  - **Overflow policy:** when the queue is full, the *new* trade is rejected and counted. Queued trades are never overwritten.
  - The queue can never grow beyond its capacity.
- **Duplicates (`TradeDeduplicator`)**
  - Keyed on `TradeId` only, compared ordinally, with a bounded FIFO history (default 50 000 ids).
  - Trades are **never** treated as duplicates because time, price and size match: separate executions legitimately share those.
  - Trades without an id are never deduplicated. They are counted as *without trade id*.
  - If more than 5 % of trades are rejected as duplicates, a warning says the provider's ids may not be unique.
- **Out-of-order timestamps**
  - Detection: a trade's timestamp is earlier than the latest one already processed.
  - These trades are counted, and the maximum lateness is recorded.
  - They are processed in arrival order, deterministically:
    - Always added to the global and per-price totals.
    - Added to each rolling window whose range still contains their original timestamp. They enter at the current clock time, so they expire one window length after their arrival.
    - A trade older than every window joins none, and is counted.
  - The window clock never moves backwards.

### 10.6 Aggregation (`Data/TradeStreamProcessor.cs`)

- **Global totals:** trade count; total, buy, sell and unknown volume; `Delta = Buy − Sell`; `ClassifiedVolume = Buy + Sell`; `AggressorCoverage = Classified / Total` (0 when there is no volume).
- **Per price level** (cumulative since subscription): tick index; total, buy, sell and unknown volume; delta; buy, sell and unknown trade counts.
- **Rolling windows** (1, 5, 15, 30 and 60 s by default), each with: total, buy, sell and unknown volume; delta; trade count; number of unique price levels; and per-price data.
  - A trade belongs to window *L* while `clock − L < t ≤ clock`. A trade exactly *L* old has expired.
  - The clock is the latest trade time, or a later time given to `AdvanceTime`.
- **Efficiency**
  - All windows share one ring buffer of compact entries, and each window keeps the ring index of its oldest trade.
  - Adding a trade costs O(windows). Each trade is expired at most once per window, and history is never rescanned.
  - Per-window, per-price tables drop a level when its last trade expires. Subtraction is exact, and fractional sizes cannot drift.
  - Memory is bounded by `MaxWindowEntries`. Reaching it evicts the oldest entry early and counts a *window eviction*.
- **Queries for Task 003 (`IOrderFlowQuery`)**
  - `GetVolumeAtPrice`, `GetBuyVolumeAtPrice`, `GetSellVolumeAtPrice`, `GetDeltaAtPrice` (tickIndex, window).
  - `GetVolumeInPriceRange`, `GetBuyVolumeInPriceRange`, `GetSellVolumeInPriceRange`, `GetDeltaInPriceRange` (lowerTick, upperTick, window). The range is inclusive.
  - Building blocks: `GetFlowAtPrice`, `GetFlowInPriceRange` and `GetWindowStats`.
  - Cumulative variants: `GetCumulativeFlowAtPrice`, `GetCumulativeFlowInPriceRange` and `GetCumulativeLevels`.
  - Asking for a window that is not configured throws `ArgumentException`.
  - No absorption scoring is implemented.

### 10.7 Live data-quality reporting

`LiveTradeStatistics` (immutable snapshot, stored in `DataCapabilityReport.Live`) tracks:
- **Counts:** trades received, valid and invalid (by reason); buy-, sell- and unknown-classified trades.
- **Volume:** total and classified live volume, and aggressor coverage.
- **Problems:** duplicates, trades without id, out-of-order trades (with max lateness), trades late beyond all windows, queue overflows, window evictions, unrecognised flags, Local-kind timestamps, off-grid prices, sequence violations and callback errors.
- **Timing and queue:** last received and last processed trade timestamps; current queue depth, capacity and peak; last and maximum processing lag.

**Live bid/ask status** (thresholds configurable, §3):

| Status | Rule |
|---|---|
| UNKNOWN | Fewer than 20 live trades processed, or no volume |
| AVAILABLE | ≥ 95 % of live volume classified |
| PARTIAL | Between the two thresholds |
| UNAVAILABLE | < 1 % classified |

**Feed state is reported separately**, so a dead feed is never mistaken for a quiet market:

| Feed state | Meaning |
|---|---|
| OFF | Disabled in the settings |
| NOT SUBSCRIBED | No handler attached |
| DISCONNECTED | The symbol's `Connection.State` is not `Connected`, even if trades arrived earlier |
| SUBSCRIBED, waiting for first trade | Connected, nothing traded yet |
| RECEIVING | At least one trade received |

Chart status lines (when *Status: show full diagnostics* is on; otherwise only a feed line that is not RECEIVING, and the warnings, are shown):
```
Live trades: RECEIVING | 12,345 received, 12,340 processed | queue 0/65,536 (peak 37) | lag 1 ms
Live bid/ask (aggressor): AVAILABLE (99.8% of volume classified)
Live totals: vol 34,567 | buy 17,000 sell 17,500 unknown 67 | delta -500
Live flow 5s: vol 120 delta +14 (6 lvls) | 60s: vol 1,530 delta -42 (12 lvls)
! <live warnings, if any>
```
- The Event log gets one summary when the live status first leaves UNKNOWN.
- That summary includes the live bid/ask status, the trade counters and any live warnings.

## 11. Historical trade data (investigation; not implemented)

- **API:** `Symbol.GetTickHistory(HistoryType, DateTime from, DateTime to)`. With `HistoryType.Last` it returns `HistoricalData` whose items are `HistoryItemLast`. Each item has `Price`, `Volume`, `AggressorFlag`, `TickDirection`, `Buyer`, `Seller`, and `TimeLeft` (UTC). All of this was verified by reflection.
- **No `TradeId`** in `HistoryItemLast`. Historical trades therefore cannot be deduplicated against live trades by id.
- Whether a connection serves tick history at all is listed in `HistoryMetadata.AllowedHistoryTypesHistoryAggregationTick`. Whether it fills `AggressorFlag` in that history depends on the provider.
- **Not tested.** No live connection was available to this build, so historical replay is **not claimed to work**.
- **Recommended design for a later milestone:**
  - An `IHistoricalTradeSource` reads `HistoryItemLast` items and maps them through the same `TradePrintFactory`, with `tradeId: null`.
  - It feeds a **separate** processor instance or a clearly separated time range.
  - The boundary is the timestamp of the first live trade, *T*. Historical trades are used only while `t < T`, and live trades from `T` on.
  - Trades at exactly `T` cannot be matched across the two sources without ids. The replay should report how many historical trades share the boundary timestamp, instead of guessing.
  - Historical coverage goes into its own statistics and is never added to the live counters.

## 12. Live data capability test (Task 002, manual)

Prerequisite: build (§2) and confirm the new DLL is in the indicator folder. Restart Quantower so it loads the new version.

1. Open ES front-month, 1-minute, add the indicator (or re-add it). The Task 001 status lines must look as before. The new lines start with `Live trades:`.
2. **Market closed or connection off:**
   - The line reads `Live trades: DISCONNECTED (connection …)`, or `SUBSCRIBED, waiting for first trade`.
   - It must **not** show AVAILABLE.
3. **Market open:** within seconds the line changes to `RECEIVING`. The received and processed counts grow, and the queue stays near 0 with lag in single-digit milliseconds.
4. After 20 or more trades, read the line `Live bid/ask (aggressor): …`. **Record AVAILABLE, PARTIAL or UNAVAILABLE**, and the coverage %, for your connection. Task 003 depends on this.
5. Cross-check the classification against Quantower's Time & Sales for a few prints. Buy prints should be at the ask and sell prints at the bid. Prints without a side must appear as *unknown*, never as buy or sell.
6. Watch the `Live flow 5s` / `60s` volumes: they rise during activity and fall back within 5 s / 60 s after it stops.
7. Check the Event log for one `[HVN Absorption Detector] … Live bid/ask` summary and the trade counters. Note any `WARNING` lines: duplicates, out-of-order trades, overflow.
8. **Unsubscribe checks:**
   - Change any setting. The indicator re-initializes, and the counts restart from 0, not doubled. Doubled counts would mean a duplicate subscription.
   - Remove the indicator from the chart. No further `[HVN Absorption Detector]` live log lines should appear, and CPU should return to idle.
9. Turn *Live trades: enabled* off. The status shows `Live trades: OFF` and the zones are unchanged.
10. Leave it running for 10+ minutes during active trading:
    - `ovf` / overflow warnings must stay absent.
    - Zones still change only on new bars, never on trades.

## 13. API compatibility notes (Quantower v1.147.14, verified by reflection and an offline probe)

| Member | Verified signature or behaviour |
|---|---|
| `Symbol.NewLast` | `event LastHandler NewLast`; `delegate void LastHandler(Symbol symbol, Last last)` |
| `Last` | `Price` (double, get), `Size` (double), `AggressorFlag`, `TradeId` (string, default **null**), `TickDirection`, `Buyer`/`Seller`; `Time` (DateTime) and `SymbolId` inherited from `MessageQuote` |
| `AggressorFlag` | `None = 0, Buy = 1, Sell = 2, NotSet = 3` (int). A new `Last` defaults to `NotSet` |
| `Last.Time` | Stored as given; `HistoryItemLast(Last)` reads its ticks as UTC regardless of `Kind` |
| `Indicator.OnClear()` | `protected virtual`, the official examples' unsubscribe hook |
| `ExecutionEntity.Dispose()` | `virtual` |
| `Symbol.Connection.State` | `ConnectionState { Connected, Connecting, Disconnected, Disconnecting, ConnectionLost, Fail }` |
| `Symbol.GetTickHistory` | `HistoricalData GetTickHistory(HistoryType historyType, DateTime fromTime, DateTime toTime)` |
| `HistoryItemLast` | `Price`, `Volume`, `AggressorFlag`, `TickDirection`, `Buyer`, `Seller`, `TimeLeft`; **no TradeId** |
| `Symbol.Id` | `string` (used as `TradePrint.SymbolId`) |

The official examples repository uses the same pattern for strategies and indicators: subscribe `NewLast` with `+=` and remove it with `-=` in `OnClear`/stop.

## 14. Performance and data-quality report (Task 002)

**Unit tests** (`dotnet test`, or here via an xUnit-compatible shim because no SDK is installed): **126 passed, 0 failed**.

| File | Coverage |
|---|---|
| `TradePrintTests.cs` (16) | Buy, sell and unknown classification; unrecognised and undefined flags; verified enum values; tick normalization; off-grid prices; timestamp preservation; invalid price, quantity and timestamp; ingestor counters |
| `TradeEventQueueTests.cs` (9) | FIFO with sequence numbers, drain batches, wrap-around, capacity and overflow (reject newest); 8 concurrent producers × 10 000 trades (nothing lost, per-producer order kept); exact overflow counting under concurrency; concurrent producers plus a consumer |
| `TradeDeduplicationTests.cs` (10) | Repeated, unique and missing ids; ordinal comparison; bounded FIFO history; identical time, price and size with different ids or no id are all aggregated; duplicates never change volume |
| `TradeStreamProcessorTests.cs` (25) | Totals, delta, coverage and zero volume; unknown volume never directional; per-price and range queries (both code paths); the Task 003 query interface; expiry of each of the 1/5/15/30/60 s windows; exclusive boundaries; out-of-order and too-late trades; determinism; a **brute-force cross-check on a 5 000-trade random stream**; ring growth; bounded memory with counted evictions |
| `LiveDataQualityTests` (14, in the same file) | AVAILABLE, PARTIAL, UNAVAILABLE and UNKNOWN statuses; unknown volume; invalid trades; queue overflow; duplicates (including the non-unique-id warning); out-of-order trades; feed state (disconnected vs waiting); historical and live separation; configurable thresholds; settings normalization |

**Mutation check.** Each of these deliberately introduced bugs made tests fail:
- An inclusive window boundary: 10+ tests failed.
- Deduplication disabled: 2 failed.
- Unknown trades counted as buys: 12+ failed.

**Throughput** (optimized build, one core, ingest + queue + drain + process, random ES-like stream over 64 price levels):

| Simulated rate | End-to-end | Per trade | Steady-state allocation | Gen0 GCs |
|---|---|---|---|---|
| 1 000 trades/s | ~2.0 M trades/s | ~490 ns | **0 B/trade** | 0 |
| 20 000 trades/s | ~2.2 M trades/s | ~450 ns | 31 B/trade (one-time ring growth to the 1 048 576-entry cap) | 0 |

ES typically prints well under 1 000 trades/s, with bursts of a few thousand. That leaves a margin of about 1 000× over the processing cost.

**Memory bounds:**

| Component | Bound |
|---|---|
| Queue | 65 536 × ~80 B ≈ 5 MB, allocated once |
| Duplicate history | 50 000 ids |
| Window ring | ≤ 1 048 576 entries × 32 B ≈ 32 MB worst case. At 1 000 trades/s it holds about 60 000 entries |
| Per-price tables | Bounded by the traded price range |

**Data-quality safeguards:** everything that can make live aggregates incomplete or suspicious is counted, shown on the chart and written to the log. Nothing is silently dropped or reclassified.

---

## 15. HVN absorption detection engine (Task 003)

> **This is an inferred absorption detector.** It sees executed trades only (Task 002) and *infers* that resting liquidity absorbed aggressive orders. It does not observe passive orders, the order book, icebergs or replenishment. A candidate means "heavy one-sided aggression made little progress at an established HVN". It does not prove that a passive participant was there.

### 15.1 What it uses from Tasks 001 and 002

The Task 002 implementation was inspected before Task 003 was built on it, and is used as it actually exists:

| Needed | Used (actual repository types) |
|---|---|
| Trades with side | `TradePrint` (`AggressorSide` Buy / Sell / Unknown), only trades that `TradeStreamProcessor.Process` returned as `Accepted` |
| Buy / sell / unknown / total / delta / coverage | `OrderFlowTotals`, built by the Task 002 `FlowAccumulator`. The same code as Task 002, so **unknown volume is never directional** |
| Baseline activity | `IOrderFlowQuery.GetWindowStats(BaselineWindow)` from the Task 002 processor |
| Zones | `HVNZoneTracker` (Task 001): active, **established** zones with stable ids |
| Zone lifecycle during a revisit | `HVNZoneTracker.BeginInteraction` / `EndInteraction` (Task 001). These freeze the zone while it is being tested |

- The task description names a `TradeDataSnapshot` type. **It does not exist in this repository.** The equivalent Task 002 types above are used instead, and no parallel aggregation system was created.
- Two small additions were made to `HVNZoneTracker`:
  - `Revision`, a change counter, so the engine re-reads zones only when they change.
  - `IsRetirementPending(id)`, so a locked zone that is due to retire is treated as retired.

```
Live trade ─► TradeStreamProcessor.Process ─► Accepted? ─► AbsorptionEngine.OnTrade
                                                              │ 1 data-quality checks (stale, gap)
                                                              │ 2 clock: expire candidates, time out interactions
                                                              │ 3 AbsorptionConfirmationEngine.OnPrice  (existing candidates only)
                                                              │ 4 zone refresh (HVNZoneTracker.Revision)
                                                              │ 5 per established zone: revisit detection / observation
                                                              ▼
                                   AbsorptionDetector (rules) ─► AbsorptionCandidate ─► AbsorptionConfirmationEngine
                                                                                         ─► ConfirmedAbsorptionSignal
Completed bar ─► AbsorptionEngine.OnCompletedBar (bar-close confirmation only)
```

The engine is independent of rendering. Its events are immutable records, drained with `DrainEvents()`. It runs under the indicator's existing lock, from the trade drain, and never inside a market-data or paint callback.

### 15.2 Revisit qualification

A zone is watched only while it is **active and established**. A zone whose retirement is pending is not watched. For each watched zone the engine tracks which side of the zone the last trade was on.

1. **Approach.** A trade at least `MinApproachDistanceTicks` outside the zone *arms* the zone, recording *from below* or *from above*. A trade closer than that does not arm it, so boundary flicker is not an approach. Crossing to the other side without a proper approach disarms it.
2. **Entry.** The first trade **inside** `[LowerTick, UpperTick]` while the zone is armed starts an **interaction**, but only if the zone is established as of that trade's time. The engine then calls `HVNZoneTracker.BeginInteraction`, which freezes the zone snapshot.
3. **Inside without an approach** is continued trading, not a revisit. This includes price that was already inside when the zone was established, and the first trade after a data failure. It never starts an interaction.
4. **Exit.** While monitoring, a trade more than `ExitDistanceTicks` outside the zone ends the interaction. The zone re-arms only from a proper approach, and a new interaction may then start.

Each interaction has its own observation, which starts empty. Nothing from before the revisit, or from an earlier interaction, can contaminate it. Unconfirmed, retired and retiring zones are never used.

### 15.3 Absorption inference

The observation holds the interaction's trades inside `[Lower − Exit, Upper + Exit]` over a rolling `ObservationWindow`. It is bounded by `MaxObservationTrades`. On every trade the detector computes:

| Quantity | Formula |
|---|---|
| Buy / Sell / Unknown / Total, Delta, Coverage | Task 002 `OrderFlowTotals`: `Delta = Buy − Sell`, `Coverage = (Buy + Sell) / Total`. Unknown counts in Total only |
| Time at zone | `now − interaction start` |
| Observation duration *D* | `min(time at zone, ObservationWindow)` |
| Baseline *B* (volume / s) | `GetWindowStats(BaselineWindow).TotalVolume / BaselineWindow`, taken once when the interaction starts, then `max(B, MinBaselineVolumePerSecond)`. Unavailable (no signal) until `BaselineWindow` of trade history exists |
| Relative volume | `RV = Total / max(D, MinObservationDuration) / B` |
| Delta imbalance | `Delta / (Buy + Sell)`, in [−1, 1] |
| Upward / downward progress (ticks) | `High − Open` and `Open − Low` of the window, where Open is the window's oldest trade |

The rules are checked in this order. The first one that fails is recorded as the interaction's `LastCheck`:

1. at least one trade
2. time at zone ≥ `MinObservationDuration`
3. Total ≥ `MinObservationVolume`
4. the baseline is available
5. Coverage ≥ `MinAggressorCoverage`
6. RV ≥ `MinRelativeVolume`
7. |imbalance| ≥ `MinDeltaImbalance`, with delta ≠ 0. **Delta > 0 → bearish, delta < 0 → bullish**
8. the aggressive side's volume ≥ `MinAggressiveVolume` (Buy for bearish, Sell for bullish)
9. progress **in the aggressive direction** ≤ `MaxPriceProgressTicks` (upward for bearish, downward for bullish)

- **Bearish absorption:** aggressive **buying** was heavy, but price did not move up. Sellers are inferred to be absorbing it.
- **Bullish absorption:** aggressive **selling** was heavy, but price did not move down.

The approach direction is recorded in the candidate but is not a filter.

### 15.4 Early candidate vs confirmed rejection

| Stage | Event | When |
|---|---|---|
| Early | `AbsorptionCandidate` (`BullishAbsorptionCandidate` / `BearishAbsorptionCandidate`) | On the first trade at which all the rules pass. **At most one per interaction.** The metrics are frozen in the candidate, and the observation is released |
| Confirmed | `ConfirmedAbsorptionSignal` (`BullishRejectionConfirmed` / `BearishRejectionConfirmed`) | Later, when price moves away from the zone in the signal's direction (§15.5) |
| Closed without confirmation | `AbsorptionCandidateClosed` (Expired / Invalidated) | Lifetime elapsed, opposite break, zone retired, data quality |

**Candidate fields:**
- signal id (`ABS-C-000001`…), interaction id, zone id, instrument
- type, direction, timestamp (the trade that completed the evidence)
- reference price and tick
- zone bounds (prices and ticks)
- approach direction
- buy / sell / unknown / total volume, delta, coverage, imbalance
- relative volume and baseline
- progress in ticks, observation trade count, interaction start, observation start and duration
- a human-readable reason
- the **settings used**, as the immutable settings record

**Confirmation fields:**
- confirmation id (`ABS-X-000001`…), original candidate id, interaction id, zone id
- type, direction, timestamp, confirmation price and tick
- distance from the zone in ticks
- candidate timestamp, time elapsed since the candidate
- whether it was confirmed by a completed bar

A confirmation is a new event; the candidate is never modified.

### 15.5 Confirmation rules (`AbsorptionConfirmationEngine`)

- **Only after the candidate.** Each trade first goes through confirmation and only then through detection, so the trade that creates a candidate can never confirm it. Prices stamped before the candidate are ignored. Completed bars must close strictly after the candidate and before its deadline.
- **Bullish:** confirmed when price is ≥ `ConfirmationDistanceTicks` **above the upper** boundary. **Bearish:** confirmed when price is ≥ that many ticks **below the lower** boundary.
- **Trade mode** (default): the confirming trade's price is used. **Completed-bar mode:** only a completed bar's **close** can confirm. Invalidation still uses trades.
- **Invalidated (opposite break):** price trades ≥ `MaxOppositeMoveTicks` beyond the **opposite** boundary.
- **Expired:** no confirmation within `MaxCandidateLifetime`. The event is stamped at the deadline.
- Each candidate is resolved **exactly once**: tracking it a second time throws, and it is removed once resolved. A confirmation without a candidate is impossible.

### 15.6 Parameters (`Configuration/AbsorptionDetectorSettings.cs`)

These are uncalibrated starting points: ES defaults, with presets for NQ and GC. Every value is clamped by `Normalized()`.

| Parameter | ES | NQ | GC | Meaning |
|---|---|---|---|---|
| `MinApproachDistanceTicks` | 2 | 3 | 2 | Ticks outside the zone that count as an approach |
| `ExitDistanceTicks` | 2 | 4 | 3 | Ticks outside the zone that end a monitoring interaction |
| `MaxInteractionDuration` | 10 min | 10 min | 10 min | A monitoring interaction with no candidate ends after this |
| `MaxConcurrentInteractions` | 16 | 16 | 16 | Bound on open interactions |
| `ObservationWindow` | 30 s | 30 s | 30 s | Rolling window of evidence |
| `MinObservationDuration` | 3 s | 3 s | 3 s | Minimum time at the zone, and the floor of the RV denominator (5 s before 2026-12-18) |
| `MaxObservationTrades` | 200 000 | 200 000 | 200 000 | Memory bound of one observation |
| `MinObservationVolume` | 200 | 80 | 50 | Total contracts in the window |
| `MinAggressiveVolume` | 120 | 50 | 30 | Contracts on the aggressive side |
| `MinDeltaImbalance` | 0.30 | 0.30 | 0.30 | \|Delta\| / classified volume |
| `MinRelativeVolume` | 2.0 | 2.0 | 2.0 | Window rate / baseline rate |
| `BaselineWindow` | 60 s | 60 s | 60 s | Must be one of the processor's windows (1/5/15/30/60 s) |
| `MinBaselineVolumePerSecond` | 5 | 2 | 1 | Baseline floor, so a dead market does not inflate RV |
| `MaxPriceProgressTicks` | 2 | 4 | 3 | Allowed progress in the aggressive direction |
| `MinAggressorCoverage` | 0.90 | 0.90 | 0.90 | Classified share of the window's volume |
| `MaxTradeLateness` | 1 s | 1 s | 1 s | A trade this far behind the engine clock is accepted at the clock time. Beyond it, the trade is stale |
| `MaxTradeGap` | 120 s | 120 s | 120 s | A longer silence between trades is a data gap |
| `ConfirmationDistanceTicks` | 4 | 8 | 6 | Distance beyond the zone needed for confirmation |
| `CompletedBarConfirmation` | off | off | off | Confirm on completed-bar closes instead of trades |
| `MaxCandidateLifetime` | 120 s | 120 s | 120 s | Candidates expire after this |
| `MaxOppositeMoveTicks` | 4 | 8 | 6 | Ticks beyond the opposite boundary that invalidate a candidate |
| `MaxPendingEvents` | 10 000 | 10 000 | 10 000 | Undrained event bound; the oldest are dropped and counted |
| `RejectionEnabled` | off | off | off | Emit rejection signals (§16.6) |
| `RejectionMaxTimeInZone` | 30 s | 30 s | 30 s | Longest touch that counts as a rejection; at most `ObservationWindow` |
| `RejectionMinVolume` | 100 | 40 | 25 | Contracts traded while price was in the zone |
| `RejectionMinAggressiveVolume` | 60 | 25 | 15 | Aggressive contracts pushing into the zone (buying from below, selling from above) |

### 15.7 State machine (one per interaction)

| From | Trigger | To | Event(s) |
|---|---|---|---|
| (no interaction) | Armed zone, established, entered from outside | **Monitoring** | `InteractionStartedEvent` |
| Monitoring | All rules pass, net selling | **BullishCandidate** | `AbsorptionCandidate` |
| Monitoring | All rules pass, net buying | **BearishCandidate** | `AbsorptionCandidate` |
| Monitoring | Exit beyond the exit distance / `MaxInteractionDuration` / zone retired / data quality | **Ended** | `InteractionEndedEvent` |
| Bullish/BearishCandidate | Confirmation distance reached (trade, or a bar close in bar mode) | **BullishConfirmed / BearishConfirmed** | `ConfirmedAbsorptionSignal`, `InteractionEndedEvent` |
| Bullish/BearishCandidate | Opposite break / zone retired / data quality | **Invalidated** | `AbsorptionCandidateClosed`, `InteractionEndedEvent` |
| Bullish/BearishCandidate | Lifetime elapsed | **Expired** | `AbsorptionCandidateClosed`, `InteractionEndedEvent` |

Confirmed, Invalidated, Expired and Ended are terminal states. The zone is released (`EndInteraction`) and may be revisited, which starts a **new** interaction after a fresh approach. This rules out:
- repeated early signals in one interaction
- more than one confirmation per candidate
- a confirmation before its candidate
- signals from unconfirmed, retired or retiring zones

### 15.8 Data quality

| Condition | Effect |
|---|---|
| No trades / volume below the minimum | No candidate (`NoTrades` / `InsufficientVolume`) |
| Coverage below `MinAggressorCoverage` | No candidate (`InsufficientCoverage`). Unknown volume never counts toward delta or direction |
| Not enough history for the baseline | No candidate (`BaselineUnavailable`) |
| Stale trade (more than `MaxTradeLateness` behind the clock) | The trade is excluded. **Every open interaction closes without a signal**: monitoring ends, candidates are invalidated with `DataQuality` |
| Data gap (more than `MaxTradeGap` between trades) | Same as a stale trade. Expiries that fell inside the gap are processed first |
| Trades lost upstream (queue overflow or callback errors, reported by the indicator via `ReportDataLoss`) | Same as a stale trade |
| After any data-quality failure | Every zone is **disarmed**. A revisit needs a fresh approach seen in good data |
| Replayed trade (sequence number ≤ the last one seen) | Ignored and counted. The processor's duplicate check (trade ids) already stops duplicates before the engine; together these mean nothing is double-counted |

`AbsorptionEngine.Statistics` counts all of the above.

### 15.9 Indicator integration

- The engine is created in `OnInit`, on the pipeline's tracker and the live trade processor, when *Absorption engine: enabled* and *Live trades: enabled* are both on.
- `DrainLiveTrades` passes every **accepted** trade to `OnTrade`. Before each batch, it reports any new queue overflows or callback errors as data loss.
- `ProcessPendingBars` passes each completed bar to `OnCompletedBar`. This is used only in completed-bar mode.
- Times in the status lines are in the chart's time zone (UTC only if converting fails).
- Default (compact) status: one line, `Absorption ES | PRICE IN ZONE, watching | last: BULL candidate 7,357.75 @ 11:24:55 -> CONFIRMED 7,359.25 @ 11:25:40 | candidates b bull / s bear, confirmed x / y`.
  - *PRICE IN ZONE, watching* appears only while price is inside an established zone it came back to, so the engine is measuring it now.
  - *last* is the latest candidate and what became of it: nothing yet (still open), `-> CONFIRMED <price> @ <time>`, `-> expired @ <time>` or `-> invalidated @ <time>`. Before the first candidate it reads *none yet*.
  - Below it, only if something is wrong: the live feed line when trades are not arriving, data warnings and errors.
- With *Status: show full diagnostics* on, the full line: `Absorption (ES): n open | candidates b bull / s bear | confirmed x / y | expired e, invalidated i | rejections r bull / s bear | last: …`. The rejection counts appear only when rejection signals are enabled.
- Diagnostic lines below it (full diagnostics only) show what the engine did with each revisit:
  - `Revisits: n | no signal: rejected a, went through b, timed out c, zone retired d, data e`, then `Absorption blocked by: <rule> k, …` and, when rejection signals are on, `Rejection blocked by: <rule> k, …` on their own lines. *Revisits* counts every time price came back into an established zone from outside. The *no signal* counts cover revisits that produced neither an absorption candidate nor a rejection signal: *rejected* means price left on the side it came from, but a rejection rule failed. *Absorption blocked by* counts the first absorption rule that failed (for example *too short*, *low relative volume*, *no buy/sell imbalance*); *rejection blocked by* the first rejection rule that failed (*too long in zone*, *low volume*, *low bid/ask coverage*, *little aggression into zone*).
  - `Last revisit: zone R-… entered at 6960.00 from above @ hh:mm:ss -> REJECTION signal`. Other outcomes: *rejected, but not a rejection signal (low volume), absorption blocked by: too short*; with rejection signals off, *pushed back out the side it came from*; *went through the zone*; *timed out*. Hover a zone to match its id.
  - `Saw: 2.3 s in zone | vol 140 (buy 95 / sell 45, delta +50) | rel. volume 1.4x | moved up 1 / down 3 ticks`: what the detector measured at its last evaluation of that revisit, over the last 30 s at most.
  - These come from `InteractionEndedEvent.LastCheck`, `LastMetrics` and `ExitedTowardApproach`.
- No alerts, sounds, log messages per signal, or orders. Chart markers for candidates and confirmations were added afterwards (§16.2).

### 15.10 No look-ahead and determinism

- An event emitted while processing trade *i* depends only on trades 1…*i*. There is no future data, no PC clock and no randomness. The engine clock is the latest trade's timestamp (the trade clock).
- The tests check this directly:
  - For **every prefix** of a 174-trade scenario (two interactions, a confirmation and an expiry), the events produced are exactly a prefix of the full run's events, and none is stamped after the last trade fed.
  - Two identical runs produce identical events.
  - Replaying all trades through the processor and the engine adds nothing.
  - Bar-driven zone updates during an interaction never add volume.

### 15.11 Limitations

- **Inferred only** (see the note at the top of this section). Absorption by hidden or iceberg orders and spoofing are indistinguishable from any other cause of little progress on heavy aggression.
- **Uncalibrated thresholds.** The ES/NQ/GC presets are starting points and must be tuned on recorded data. Relative volume depends on the 60 s baseline, which is taken when the interaction starts and includes the entering trade.
- **Live trades only.** The engine starts with the live subscription. It needs `BaselineWindow` (60 s) of trades before it can signal. Historical trade replay is not implemented (§11).
- **Trade clock.** In a quiet market, expiry and timeout happen on the next trade, not on the PC clock. Expiry events are still stamped at their true deadline.
- **Completed-bar mode ordering.** Bars are processed after the trades drained in the same update. A bar can therefore close after a later trade has already invalidated the candidate; invalidation wins.
- **Overlapping zones.** A session zone and a rolling zone at the same prices are separate zones. Both can produce interactions and candidates for the same price action.
- Directional rules do not use the approach direction. For example, a bearish candidate can come from a revisit from above. The direction is recorded in the candidate for later filtering.

### 15.12 Tests (Task 003)

Run them the same way as before: `dotnet test HVNAbsorptionDetector\Tests\HVNAbsorptionDetector.Tests.csproj`. The test project links `Absorption\**`. All data is synthetic and deterministic: fixed timestamps, prices and sizes, with no random data.

| File | Coverage |
|---|---|
| `AbsorptionDetectorTests.cs` (17) | Bearish and bullish positives; substantial progress (both directions); progress measured only in the aggressive direction; insufficient volume, duration, aggressive volume, imbalance and relative volume; baseline unavailable and floor; low coverage; unknown never in delta; unknown-only flow; empty observation; window expiry of totals and extremes; price range; bounded memory; presets and normalization |
| `AbsorptionConfirmationTests.cs` (12) | No confirmation without a candidate; bullish and bearish distance; only once; prices before the candidate ignored; opposite-break invalidation; expiry stamped at the deadline; external invalidation once; double tracking throws; completed-bar mode (before, at and after the candidate, at the deadline); bar-mode invalidation by trades; bars ignored in trade mode |
| `AbsorptionEngineTests.cs` (42) | **Qualification:** established revisit; unconfirmed zone; zone usable only from establishment; retired zone; continued trading inside; zone established while price inside; boundary flicker; exit then a clean re-entry with no contamination; new interaction after a candidate closes. **Signals:** full candidate field check (bearish); bullish; progress and volume negatives in both directions; one early signal per interaction. **Data quality:** unknown not directional; low coverage; no trades; no baseline; stale trade; tolerated small lateness; data gap; approach before a gap or data loss does not qualify; data loss invalidates a candidate. **Confirmation:** bearish (all fields) and bullish; none before a candidate; the creating trade cannot confirm; once only; expiry; opposite break; zone retired while monitoring or as a candidate; completed-bar mode. **Look-ahead/determinism:** lifecycle; every prefix; identical replay; replayed trades not double-counted; zone updates add no volume. **Bounds:** pending events; baseline window validation |

**Mutation check.** Each of these deliberately introduced engine bugs made tests fail:
- No approach requirement: 5 tests failed.
- Confirmation step removed: 6 failed.
- No replay guard: 1 failed.
- No stale check: 1 failed.
- No disarm after a data failure: 1 failed. The test for this case was added because the first run did not catch this bug.

### 15.13 Live test procedure (manual; done, results below)

1. Build and deploy (§2) and restart Quantower. Open ES, 1-minute, and add the indicator. Turn on *Status: show full diagnostics* for this test. The status shows `Absorption (ES): waiting for live trades`, then the counts line once trades flow.
2. During active trading, watch for `open` to rise when price re-enters a drawn, established (solid) zone from outside. It should fall back to 0 when price leaves. *Revisits* should go up by one each time, and *Last revisit* should name that zone and, once price leaves, why no candidate was produced.
3. When a candidate appears, `last: BEAR candidate 5xxx.xx @ hh:mm:ss` (or BULL) is shown. Within 2 minutes it either confirms (`BEAR confirmed …`), or the expired/invalidated counts rise.
4. Change a setting. All counts restart from 0.
5. Record the number of revisits, candidates and confirmations per session, and the *blocked by* counts. Use these numbers to calibrate the presets.

**Results (Rithmic, 30 s charts, times in chart time, Pacific).** Task 003 was marked complete on 2026-12-22.

| Date | Instrument | What was seen |
|---|---|---|
| 2026-12-16 | ES | Live data healthy, both zones held. 0 candidates in about 13 minutes. Revisit diagnostics were added in response (§15.9). |
| 2026-12-18 (morning) | ES | 22 revisits, 0 candidates. Blocked by: low relative volume 12, too short 6, low volume 2, no imbalance 2. A fast wick rejection ended "too short" (under 5 s). The minimum time was lowered to 3 s and the rejection signal added (§16.6). |
| 2026-12-18 (later) | ES | 62 revisits, 4 bullish candidates, 1 confirmed (11:14 at 7,358). Blocked by: low relative volume 16, too short 10. |
| 2026-12-21 | NQ | Thin-band NQ zones drawn as intended (§16.7). 0 candidates during a slow midday. No bubbles all morning at a minimum of 100, which led to the automatic minimum of 40 (§16.8). |
| 2026-12-22 | NQ | BULL candidate at 27,697.25 (08:42:58) on the session zone at 27,700, confirmed at 27,699.00 (08:43:06), 8 s later. Price then rose to about 27,727 within about 12 minutes. About a dozen bubbles an hour at the automatic minimum of 40. |

Steps 1 to 4 behaved as described. Revisits were counted, and the last revisit named its zone and why no signal was produced. Candidates confirmed or expired within the window, and counts restarted after a settings change (also confirmed in the Task 002 test, §12). Step 5, calibration, continues from session reports (§2.1): the thresholds are not final, and one confirmed NQ signal says nothing yet about reliability.

---

## 16. Large-trade bubbles and absorption markers

Added after Task 003, so that order flow and absorption signals can be read on the chart instead of in the status line. Both are drawn from **live trades only**. Bars from before the indicator was added have no bubbles, because historical trade replay is not implemented (§11).

### 16.1 Large-trade bubbles (`Data/LargeTradeAggregator.cs`, `Visualization/OrderFlowRenderer.cs`)

- **Input:** every live trade the Task 002 processor **accepted**, so duplicates and invalid trades never appear or double a bubble.
- **Merging.** One aggressive order that fills against several resting orders is usually reported as several prints with (almost) the same timestamp. Consecutive prints are merged into one trade when all of these hold:
  - they have the same aggressor side;
  - the time does not go backwards;
  - each print follows the previous one by at most the *merge window* (5 ms).
  
  Prints with no aggressor side are never merged.
- **Shown** when the merged size is at least the *minimum size* (auto: ES 100, NQ 40; §16.8). A trade that is still merging is drawn immediately and grows.
- **Drawing:**
  - The bubble sits at the trade's time and its volume-weighted average price.
  - **Green** = aggressive buy (lifted the offer). **Red** = aggressive sell (hit the bid). **Grey** = no side.
  - The area is proportional to size, so 4× the minimum gives 2× the radius, capped at 15 px × scale (60 px at the default scale of 4).
  - The size is written inside bubbles of radius 10 px or more. Since 2026-12-22 the numbers are drawn after every circle, so a later bubble never covers one. Where two numbers would collide, only the bigger trade's is drawn; hover the other bubble to see its size (`BubbleLabelLayout`, tests `BubbleLabelLayoutTests`, render probe `probe.overlap.png`).
  - A **sweep** across several prices also gets a thin vertical line over the swept range.
- **Hover** a bubble to see the side, size, average price, swept range, number of prints and time (chart time zone, milliseconds).
- **Bounds:** the newest 5 000 large trades are kept, and at most 1 500 visible bubbles are drawn per frame (the most recent).
- **What bubbles are not:** they are executed aggressive trades. They do **not** show resting orders or the order book (Level 2 is out of scope). "Hitting the book" here means an aggressor traded against it.

### 16.2 Absorption markers (`Absorption/AbsorptionMarkers.cs`)

Markers are drawn in gold at the candidate's time and reference price:

| Marker | Meaning |
|---|---|
| Hollow **▲** below the price | Bullish absorption candidate (aggressive selling absorbed) |
| Hollow **▼** above the price | Bearish absorption candidate (aggressive buying absorbed) |
| Filled triangle + dashed line to a dot | Confirmed. The dot is the confirmation time and price |
| Grey hollow triangle | Expired or invalidated |

- Hover a marker to see the direction, the candidate's price and time, the zone, volume and delta, and the outcome.
- The newest 500 markers are kept.

### 16.3 Verification

- **Unit tests** (`LargeTradeTests.cs`, 13; `ZoneVolumeStartTests.cs`, 6). They cover:
  - minimum size;
  - single prints;
  - merged sweeps (VWAP, range, prints, times);
  - the gap limit;
  - no merging across sides or for unknown prints;
  - zero merge window;
  - time going backwards;
  - a growing trade and version changes;
  - bounded storage;
  - bubble radius;
  - duplicates not doubling a bubble;
  - the marker lifecycle (confirmed and expired) from a real engine run;
  - resolved markers never changing, and the marker store bound.
  - the profile's first-traded time per price range, including rolling expiry;
  - zones keeping their volume start from creation, and rejecting a volume start after creation;
  - zones are never drawn at full strength before they were established;
  - a zone is selected when only its forming part is visible;
  - pipeline zones never start after creation.
- **Offline render probe.** The real `OrderFlowRenderer` drew onto a bitmap through proxies of Quantower's `IChartWindow` and its coordinates converter. Pixel checks passed for:
  - green, red and grey bubbles;
  - the sweep line;
  - the filled confirmed marker and its confirmation dot;
  - the hollow candidate and the grey expired marker;
  - both tooltips.
- **Not yet checked live.** `GetChartX` was verified in Task 001 at bar boundaries only. Whether Quantower places a time *inside* a 1-minute bar proportionally or at the bar's start must be confirmed on a live chart. If it uses the bar's start, all of a minute's bubbles stack in one column.

### 16.4 Display updates

- **Zones start where their volume began.** Each zone is drawn from `VolumeStartUtc` (§5) instead of starting abruptly at its establishment. Until `EstablishedAt` it is lighter, with faint dashed edges, because it was still forming and was not usable. From then on it is drawn at full strength. Hover a zone to see *Vol. from*.
- **Status text** starts one line lower (44 px below the chart's top), so it no longer runs under Quantower's own indicator-name label.
- **Bubbles** default to a scale of 4.0 and, since 2026-12-21, an automatic minimum size (§16.8). A saved chart keeps the values it was saved with.
- **Changing any setting re-initializes the indicator.** Bubbles and absorption markers collected so far are cleared, because they come from live trades only.

### 16.5 Zone hysteresis (keep vs create thresholds)

**Why.** Zones used to disappear and come back for no visible reason. Detection uses relative thresholds (RV ≥ 1.5, prominence ≥ 0.30), and a node hovering around them passes on one bar and fails on the next. After 3 misses the zone retired. If the node then passed again, it came back as a **new** zone with a new id, and needed 3 more bars before it was established again.

**What changed.** Each snapshot also runs a second detection on the same profile, at the lower **keep** thresholds (RV ≥ 1.2, prominence ≥ 0.15). This follows the tracker's normal update rules:
- An **established** zone that no full detection matched stays active while a keep-level node overlaps it. Its range, peak, RV and prominence follow that node. It is marked **held**, and the tooltip shows `HELD (below create threshold)`.
- Keep detections **never create** zones, and never count toward establishing a candidate. New zones still need 3 consecutive full detections.
- A keep detection that overlaps a full detection is ignored. A held zone therefore cannot be kept alive by, or spread onto, a neighbouring node that qualifies by itself.
- While a zone is locked by an absorption interaction, a held update is parked like any other update and applied when the interaction ends.
- When the node falls below the keep thresholds too, the zone misses and retires as before.
- Nothing changes about look-ahead (§5): both detections use the same completed-bar profile.

**Measured effect (synthetic data, not market data).** Rolling source, 10 random-walk series of 4 140 one-minute bars each. Averages per series:

| | zones created | established zones retired | flickers¹ | median established lifetime (bars) | established zones on chart (avg) | share of established zone-bars held |
|---|---|---|---|---|---|---|
| off (keep = create) | 23.1 | 21.1 | 4.8 | 214 | 1.28 | 0 % |
| on (1.2 / 0.15) | 17.8 | 16.0 | 0.3 | 306 | 1.35 | 5.8 % |

¹ An established zone disappears and an overlapping zone appears within 30 bars, which is the "disappears and reappears" pattern.

Flickers fell by about 94 %, and zones live about 40 % longer. The number of zones on the chart barely changes, so hysteresis steadies the existing zones rather than adding more. These figures only show the mechanism works. The real effect on ES must be checked on a live chart.

**Tests** (`ZoneHysteresisTests.cs`, 7). They cover:
- holding an established zone, with the same id, then releasing it;
- normal retirement without keep detections;
- keep detections never creating zones or holding candidates;
- a keep detection that overlaps a full detection holding nothing;
- held updates parked during an interaction;
- clamping the keep thresholds;
- the keep detector existing only when hysteresis is on.

All 223 unit tests pass, including the prefix-replay look-ahead test. The smoke test and the render probe pass as well.

### 16.6 Rejection signal

**Off by default** since 2026-12-20: the focus is absorption at HVNs. Turn it on with *Rejection signals: enabled*. When off, no rejection markers are drawn and the status shows no rejection counts.

**Why.** Live on 2026-12-18, price poked into a session zone from below for under 5 seconds and was pushed straight back out. It looked like a clean rejection, but it was not an absorption candidate: absorption needs price to *stall* in the zone for a minimum time while aggression fails to move it. A fast touch-and-reject is a different pattern, so it now has its own signal. At the same time, the absorption minimum time in the zone (`MinObservationDuration`) went from 5 s to 3 s.

**Definition.** A revisit of an established zone produces a rejection signal when all of these hold:
1. It leaves the zone on the side it came from, more than `ExitDistanceTicks` beyond the edge (from below → back out below).
2. It never became an absorption candidate. Once there is a candidate, the confirmation rules (§15.5) decide what happens.
3. Time in the zone ≤ `RejectionMaxTimeInZone` (30 s).
4. Volume traded while in the zone ≥ `RejectionMinVolume` (ES 100, NQ 40, GC 25).
5. Bid/ask coverage of that volume ≥ `MinAggressorCoverage` (90 %).
6. Aggressive volume **into** the zone ≥ `RejectionMinAggressiveVolume` (ES 60, NQ 25, GC 15): buying for a revisit from below, selling from above. Someone tried to push through and failed.

From below, the signal is **bearish** (buyers pushed back out below). From above, it is **bullish**. The minimums are half the absorption ones, because a rejection is brief. They are uncalibrated starting points.

**No look-ahead.** The signal is decided on the trade that leaves the zone, from the revisit's own trades before that trade. The exiting trade is not counted in the volumes. There is no separate confirmation stage: price leaving the zone is the reaction.

**On the chart.** A cyan diamond sits just outside the zone edge price came from, at the time price left. An arrow points the way price was pushed. Hover it to see:
- entry and exit price and time, and the time in the zone;
- the deepest price reached and how many ticks into the zone that was;
- buy and sell volume, delta, and the aggressive volume into the zone.

It is drawn when *Absorption: show markers on chart* is on. The status line counts `rejections b bull / s bear`, and *last:* shows the newest signal.

**Event.** `RejectionSignal` (id `ABS-R-…`) is emitted before the interaction's `InteractionEndedEvent`. That event carries `RejectionCheck`, the first rejection rule that failed (or `Passed`), and `RejectionSignalId`.

**Tests** (`AbsorptionRejectionTests.cs`, 12). They cover:
- bearish and bullish rejections, with every field checked;
- going through the zone is not a rejection;
- too long in the zone, too little volume, no aggression into the zone, and unclassified volume each block the signal;
- disabled means not evaluated;
- an absorption candidate is never also a rejection;
- every prefix of a trade stream gives a prefix of the events, and the signal appears exactly when the exiting trade arrives;
- markers are stored separately and bounded;
- presets and normalization.

A mutation check broke the logic six ways, and every one was caught:
- any exit side counts;
- no aggression rule;
- no time rule;
- swapped direction;
- wrong aggressive side;
- the disabled setting ignored.

The render probe checks the bearish and bullish markers' position, arrow direction and tooltip. All 237 unit tests, the smoke test and the render probe pass.

**Using it on NQ.** The *Absorption preset* is *Auto* by default, so an NQ or MNQ chart uses the NQ column of §15.6 automatically. Since 2026-12-21 the zone settings have an NQ preset too (§16.7). The large-trade minimum is automatic too: 40 contracts on NQ (§16.8). An earlier version of this README said 100 suited NQ; a live NQ morning on 2026-12-21 showed no merged trade of 100 or more, so that was wrong.

### 16.7 Thin-band zones and the NQ zone preset

**Why.** Zones drawn from the node's shape were 2–4 times wider, relative to price movement, than the HVN bands other traders use. Two reference charts (an NQ short and a long on another platform, 2026-12-20) both drew thin bands of even width at the node's key price. Absorption measures from the zone edges: a wide zone puts its far edge, and therefore confirmation, a long way from the node's price. The user also chose to focus on NQ.

**Thin band (default).** The node is still found exactly as in §4 (steps 1–12), and its extent still decides how the zone is tracked: which detection matches which zone, establishment, hysteresis and retirement. Only the zone's edges change, to the peak price ± the band half-width. Those edges are drawn and used by the absorption engine (revisits, exit, confirmation and invalidation distances), and the label's volume and buy/sell share are taken over them. The peak can move inside a wide node without the zone changing identity; the band moves with it. *Zone width = Node shape in the profile* restores the previous edges.

**Presets.** *Zone preset = Auto* applies:

| Setting | ES / MES | NQ / MNQ |
|---|---|---|
| Smoothing radius | 3 ticks | 5 ticks |
| Local window half-width | 20 ticks | 80 ticks (20 points) |
| Zone merge distance | 2 ticks | 4 ticks |
| Band half-width | 2 ticks (zone 1¼ points) | 3 ticks (zone 1¾ points) |

NQ spreads its volume over roughly 4–5 times as many ticks as ES, so its window and smoothing are larger: with the ES values it would find many small, noisy nodes. Relative-volume, prominence and hysteresis thresholds are unitless and the same for both. Other symbols, and *Custom*, use the inputs. These are starting points, not calibrated. The status (*full diagnostics*) shows the values in use: `Zones: NQ preset | band ±3 ticks around the peak | smoothing 5, window ±80, merge 4 ticks`.

**Labels.** `S 26,815.25  1,234 | 56%`: the peak price, the volume inside the zone, and the dominant side's share of it (green buyers, red sellers). The tooltip adds the buy and sell volume, the node's extent, RV and prominence.

**Verification.** `ZoneBandTests.cs` (6 tests):
- band edges are peak ± half-width, with the node kept;
- the band changes no zone's id, node, peak, creation, establishment, retirement or held state;
- a peak moving across a wide node keeps the same zone;
- volume and buy/sell come from the band only;
- held zones get the band too;
- the presets, Custom, and normalization.

Four deliberate bugs were each caught: tracking on bands, keep detections without a band, volume summed over the node, and edges ignoring the band. The smoke test checks that an MNQ chart gets the NQ preset, that *Custom* keeps the inputs, and the status line. The render probe shows the new label and tooltip. All 243 unit tests pass.

### 16.8 Automatic bubble size and the size readout

Added on 2026-12-21, after a live NQ morning at a minimum of 100 contracts drew no bubbles at all.

- **Auto minimum.** *Large trade minimum size* is now 0 by default, meaning automatic by instrument (`LargeTradeSettings.DefaultMinQuantity`):

  | Root | Minimum |
  |---|---|
  | ES, MES | 100 |
  | NQ, MNQ | 40 |
  | Anything else | 25 |

  An NQ contract is worth about 1.5 ES contracts and NQ trades about 2.5 times fewer contracts, so 40 on NQ is roughly as rare as 100 on ES. The micro contracts use their full-size values until they are tuned. Any value above 0 is used as is. **A chart saved with 100 keeps 100**: set it to 0 to get the automatic value.
- **Size readout.** With *Status: show full diagnostics* and bubbles on, one more status line:

  `Large trades: bubbles from 40 (auto NQ), 12 shown | sizes seen >=20: 340, >=40: 12, >=60: 4, >=100: 0, >=200: 0 | biggest 87 sell @ 06:31:04`

  It counts **every** merged trade since the indicator started, shown or not, using the same merge rule as the bubbles. Use it to choose the minimum from what the instrument really trades: a minimum where a few to a few dozen trades per hour qualify keeps only the trades that stand out.
- **Tests:** `SizeTallyAndBiggestCountEveryMergedTradeShownOrNot`, `DefaultMinimumSizePerInstrument`. The offline smoke test checks the readout line on the real drain path.
- **Not yet checked live.** Whether 40 is the right NQ minimum must come from the readout on a live session.
