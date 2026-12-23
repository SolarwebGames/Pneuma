# Pneuma

Pneuma is a high-performance atmospheric simulation system designed for complex gas and condensed-phase transport, thermal transfer, combustion, and biological exchange. It targets `.NET 10` (`net10.0`) on CoreCLR for RimWorld 1.7, executing across Waylith's job runtime with SIMD-vectorized kernels.

## Repository Structure

- **src/Pneuma/**: Core simulation library (`Pneuma.csproj` → `SolarWeb.Pneuma.dll`).
  - **Shared/**: Foundational blittable types, SIMD math/flux kernels, and constants.
  - **Jobs/**: High-performance physics, transport, and metabolism jobs.
  - **Simulation/**: `AtmosphereManager`, grid buffers, topology mutation, and orchestration logic.
- **tests/Pneuma.Tests/**: NUnit test suite (`Pneuma.Tests.csproj`).
- **bench/Pneuma.Bench/**: Benchmark runner (`Pneuma.Bench.csproj`).
- **Docs/**: Architecture and migration notes (including `Port-1.7.md` and `BurstVectorizedLoops.md`).
- **Pneuma.sln**, **Directory.Build.props**, **UnityCompat.targets**, **DeployToKalyphos.targets**, **GlobalUsings.cs**: Solution and shared MSBuild configuration.

## Overview

The simulation operates on a region-based graph for efficient macro-scale transport while supporting cell-level precision through dynamic region splitting — any cell can split out of its static region for localized fidelity. Key physical processes and subsystems include:

- **Gas & Condensed-Phase Transport**: Pressure- and concentration-driven diffusion, buoyancy-driven convection, eddy mixing, expansion cooling, forced-air advection, and liquid/solute transport across pipes and regions.
- **Outdoor Plumes**: Gas that leaves the map stays in the open air as a plume carried by wind, eddies and buoyancy until it is indistinguishable from ambient (`AtmosphereManager.OutdoorGas`; off until the host sets `Enabled`).
- **Thermal Transfer**: Structural heat capacity, radiative heat transfer across region faces and to vacuum, and thermostatted heat-source appliances (`SetHeatSource` / `EnqueueHeat`).
- **Phase Transitions**: Condensation, evaporation, freezing, and solute solubility within vessels and atmospheric regions.
- **Combustion**: Multi-gas chemical reactions with thermal energy release and byproduct production. Burn rate follows a flame front crossing the region, from each fuel's measured burning velocity, the mixture and the region's size.
- **Metabolism & Plants**: A branchless SIMD-vectorized model for biological gas exchange using an Array of Structures of Arrays (AoSoA) layout, alongside plant flux limiting and nutrient circulation.
- **Diagnostics**: `PneumaLog` host logger facade, `TickCrashTracer` per-tick breadcrumbs, `TickProfiler`, and a `DEBUG` transport mass-conservation ledger.

## Prerequisites & Building

Pneuma compiles against RimWorld 1.7's `UnityStubs.dll` and `Waylith.dll` (via `UnityCompat.targets`).

1. Install the **.NET 10 SDK**.
2. Ensure `RimWorldDir` points to your RimWorld 1.7 installation (defaults to `D:\Steam\steamapps\common\RimWorld\` in `Directory.Build.props`).
3. Build the solution:

```powershell
dotnet build Pneuma.sln
```

To override the RimWorld path from the command line:

```powershell
dotnet build Pneuma.sln -p:RimWorldDir="C:\Path\To\RimWorld\"
```

### Deployment to Kalyphos

When `Kalyphos` is present alongside `Pneuma` (such as in the `DeadOrbit` workspace), `DeployToKalyphos.targets` automatically copies `SolarWeb.Pneuma.dll` to Kalyphos's `1.7\Assemblies\` output directory on build. To skip automatic deployment:

```powershell
dotnet build src/Pneuma/Pneuma.csproj -p:PneumaDeployToKalyphos=false
```

## Quick Start

### 1. Initialization

Register the atomic and gas definitions, build the grid, and initialize `AtmosphereManager`:

```csharp
// 1. Define Atoms and Gases
var atoms = new List<AtomDefinition> { /* ... */ };
var gases = new List<GasDefinition> { /* ... */ };

// 2. Build the Grid
var config = new SimulationConfig { /* ... */ };
var grid = AtmosphereGridBuilder.RebuildSimulation(config, new GasRegistry());

// 3. Initialize the Manager
var manager = new AtmosphereManager(grid);
manager.Initialize(atoms, gases);
```

### 2. Topology Management

Update connection properties (e.g., doors, vents, pumps) or split cells into dynamic regions:

```csharp
// Update connection properties
AtmosphereGridBuilder.UpdateRegionFaceProperties(
  grid,
  faceIndex,
  permeability,
  thermalConductivity,
  minColDia,
  maxColDia,
  flowDir, // sbyte: -1, 0, or 1
  pumpRate,
  maxPumpPressureKpa,
  regulatorKpa
);

// Queue a cell split for localized precision
manager.EnqueueSplit(worldCellIndex);
```

### 3. Simulation Loop

Advance the simulation on each tick. `manager.Tick` handles synchronization, job scheduling, and maintenance:

```csharp
manager.Tick(dt, elapsedTicks: 1);
```

## Tests & Benchmarks

Run the NUnit test suite:

```powershell
dotnet test tests/Pneuma.Tests/Pneuma.Tests.csproj
```

Run the benchmark suite:

```powershell
dotnet run --project bench/Pneuma.Bench/Pneuma.Bench.csproj -c Release
```

## Contributing

Contributions are welcome! Please follow these guidelines to maintain the project's standards:

### Code Conventions

- **Indentation**: Use **2 spaces** for indentation.
- **Data Layout**: Keep shared data structures (in `src/Pneuma/Shared`) **blittable** for SIMD and job-system compatibility.
- **Performance**: Avoid managed allocations (garbage collection) within the simulation loop and jobs.
- **Style**: Follow standard C# naming conventions (`PascalCase` for types/methods/properties, `camelCase` for local variables).

### Bug Reports

If you find a bug, please open an issue with:

1. **Reproduction Steps**: A clear, numbered list of steps to reproduce the issue.
2. **Expected vs. Actual Behavior**: What you expected to happen and what actually happened.
3. **Environment Details**: .NET SDK version, RimWorld version, and target platform.
4. **Logs**: Relevant `PneumaLog` or `TickCrashTracer` output, if applicable.

### Pull Requests

1. **Fork the Repository**: Create your own fork and branch off `main`.
2. **Commit Changes**: Ensure your commits are descriptive and follow the project's code conventions.
3. **Tests**: Add tests in `tests/Pneuma.Tests/` for any new features or bug fixes and verify `dotnet test` passes.
4. **Submit**: Open a PR against `main` with a clear description of the problem solved or feature added.

For major changes, please open an issue first to discuss your proposed updates.

## License

This project is licensed under the [MIT License](LICENSE).
