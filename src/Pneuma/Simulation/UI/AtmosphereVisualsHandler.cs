using System;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Data;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using SolarWeb.Pneuma.Jobs.UI;
using SolarWeb.Pneuma.Scheduling;

namespace SolarWeb.Pneuma.Simulation.UI
{
	public class AtmosphereVisualsHandler : IDisposable
	{
		private const int FlowDiffusionPasses = 10;
		private readonly AtmosphereManager manager;
		private AtmosphereGrid State => manager.State;

		public NativeArray<Color32> PressurePixelBuffer;
		public NativeArray<Color32> DangerPixelBuffer;
		public NativeArray<Color32> SpectrographPixelBuffer;

		public NativeArray<Color32> PressureLUT;
		public NativeArray<Color32> DangerLUT;
		public NativeArray<Color32> SpectrographLUT;

		public NativeList<FlowArrowData> FlowArrows;
		public NativeList<FlowCellSample> FlowFieldCells;
		public NativeList<FlowCellSample> FlowFieldChevrons;
		public NativeList<StressPointData> StressPoints;
		public NativeList<ThermalPointData> ThermalPoints;
		public NativeList<AmbientGasPointData> AmbientGasPoints;
		public NativeList<PhaseChangePointData> PhaseChangePoints;

		// Scratch buffers for wall/room-aware scalar overlay smoothing
		private NativeArray<float> pressureScalarA;
		private NativeArray<float> pressureScalarB;
		private NativeArray<byte> pressureValidMask;

		private NativeArray<float> spectroScalarA;
		private NativeArray<float> spectroScalarB;
		private NativeArray<byte> spectroValidMask;

		// Scratch ping-pong buffers for cell-diffused flow field
		private NativeArray<float2> flowVelA;
		private NativeArray<float2> flowVelB;
		private NativeArray<float3> flowColorA;
		private NativeArray<float3> flowColorB;
		private NativeArray<float> flowWeightA;
		private NativeArray<float> flowWeightB;
		private NativeArray<int4> flowBounds;

		public bool PressureVisualsRequested { get; set; }
		public bool DangerVisualsRequested { get; set; }
		public bool FlowVisualsRequested { get; set; }
		public bool SpectrographVisualsRequested { get; set; }
		public bool VFXVisualsRequested { get; set; }
		/// <summary>
		/// Host is throttling VFX prep (still visible, just not recomputed this step): keep the last
		/// prepared VFX lists marked ready instead of clearing the flag.
		/// </summary>
		public bool VFXReuseLastData { get; set; }

		public int SelectedMetabolismBatchIdx { get; set; } = -1;
		public int SelectedGasId { get; set; } = -1;

		public bool IsPressureDataReady { get; private set; }
		public bool IsDangerDataReady { get; private set; }
		public bool IsFlowDataReady { get; private set; }
		public bool IsFlowFieldDataReady { get; private set; }
		public bool IsSpectrographDataReady { get; private set; }
		public bool IsVFXDataReady { get; private set; }

		public bool ConsumePressureDataReady() { if (!IsPressureDataReady) return false; IsPressureDataReady = false; return true; }
		public bool ConsumeDangerDataReady() { if (!IsDangerDataReady) return false; IsDangerDataReady = false; return true; }
		public bool ConsumeFlowDataReady() { if (!IsFlowDataReady) return false; IsFlowDataReady = false; return true; }
		public bool ConsumeFlowFieldDataReady() { if (!IsFlowFieldDataReady) return false; IsFlowFieldDataReady = false; return true; }
		public bool ConsumeSpectrographDataReady() { if (!IsSpectrographDataReady) return false; IsSpectrographDataReady = false; return true; }
		public bool ConsumeVFXDataReady() { return IsVFXDataReady; }

		private JobHandle lastPressureJob;
		private JobHandle lastDangerJob;
		private JobHandle lastFlowJob;
		private JobHandle lastFlowFieldJob;
		private JobHandle lastSpectrographJob;
		private JobHandle lastVFXJob;

		public AtmosphereVisualsHandler(AtmosphereManager manager)
		{
			this.manager = manager;

			int cellCount = State.MapWidth * State.MapHeight;
			PressurePixelBuffer = new NativeArray<Color32>(cellCount, Allocator.Persistent);
			DangerPixelBuffer = new NativeArray<Color32>(cellCount, Allocator.Persistent);
			SpectrographPixelBuffer = new NativeArray<Color32>(cellCount, Allocator.Persistent);

			FlowArrows = new NativeList<FlowArrowData>(1024, Allocator.Persistent);
			FlowFieldCells = new NativeList<FlowCellSample>(4096, Allocator.Persistent);
			FlowFieldChevrons = new NativeList<FlowCellSample>(1024, Allocator.Persistent);
			StressPoints = new NativeList<StressPointData>(512, Allocator.Persistent);
			ThermalPoints = new NativeList<ThermalPointData>(512, Allocator.Persistent);
			AmbientGasPoints = new NativeList<AmbientGasPointData>(1024, Allocator.Persistent);
			PhaseChangePoints = new NativeList<PhaseChangePointData>(512, Allocator.Persistent);

			PressureLUT = new NativeArray<Color32>(256, Allocator.Persistent);
			DangerLUT = new NativeArray<Color32>(256, Allocator.Persistent);
			SpectrographLUT = new NativeArray<Color32>(256, Allocator.Persistent);
			InitializeLUTs();
		}

		private void EnsureScalarBuffers(int requiredSize, ref NativeArray<float> bufA, ref NativeArray<float> bufB, ref NativeArray<byte> mask)
		{
			if (!bufA.IsCreated || bufA.Length != requiredSize)
			{
				if (bufA.IsCreated) bufA.Dispose();
				if (bufB.IsCreated) bufB.Dispose();
				if (mask.IsCreated) mask.Dispose();
				bufA = new NativeArray<float>(requiredSize, Allocator.Persistent);
				bufB = new NativeArray<float>(requiredSize, Allocator.Persistent);
				mask = new NativeArray<byte>(requiredSize, Allocator.Persistent);
			}
		}

		private void EnsureFlowFieldBuffers(int requiredSize)
		{
			if (!flowVelA.IsCreated || flowVelA.Length != requiredSize)
			{
				if (flowVelA.IsCreated) flowVelA.Dispose();
				if (flowVelB.IsCreated) flowVelB.Dispose();
				if (flowColorA.IsCreated) flowColorA.Dispose();
				if (flowColorB.IsCreated) flowColorB.Dispose();
				if (flowWeightA.IsCreated) flowWeightA.Dispose();
				if (flowWeightB.IsCreated) flowWeightB.Dispose();
				if (flowBounds.IsCreated) flowBounds.Dispose();

				flowVelA = new NativeArray<float2>(requiredSize, Allocator.Persistent);
				flowVelB = new NativeArray<float2>(requiredSize, Allocator.Persistent);
				flowColorA = new NativeArray<float3>(requiredSize, Allocator.Persistent);
				flowColorB = new NativeArray<float3>(requiredSize, Allocator.Persistent);
				flowWeightA = new NativeArray<float>(requiredSize, Allocator.Persistent);
				flowWeightB = new NativeArray<float>(requiredSize, Allocator.Persistent);
				flowBounds = new NativeArray<int4>(1, Allocator.Persistent);
				flowBounds[0] = new int4(0, 0, -1, -1);
			}
		}

		private void InitializeLUTs()
		{
			for (int i = 0; i < 256; i++)
			{
				float normalized = i / 255f;
				float t = normalized * 4.0f;
				Color c;
				if (t <= 1.0f) c = Color.Lerp(Color.blue, Color.cyan, t);
				else if (t <= 2.0f) c = Color.Lerp(Color.cyan, Color.green, t - 1.0f);
				else if (t <= 3.0f) c = Color.Lerp(Color.green, Color.yellow, t - 2.0f);
				else c = Color.Lerp(Color.yellow, Color.red, t - 3.0f);
				PressureLUT[i] = c;
			}

			for (int i = 0; i < 256; i++)
			{
				float normalized = i / 255f;
				Color c;
				if (normalized <= 0.5f) c = Color.Lerp(new Color(1, 1, 0, 0), Color.yellow, normalized * 2f);
				else c = Color.Lerp(Color.yellow, Color.red, (normalized - 0.5f) * 2f);
				DangerLUT[i] = c;
			}

			for (int i = 0; i < 256; i++)
			{
				float normalized = i / 255f;
				SpectrographLUT[i] = Color.Lerp(new Color(1, 1, 1, 0), Color.white, normalized);
			}
		}

		public JobHandle ScheduleVisualsJobs(JobHandle dependency)
		{
			IsPressureDataReady = false;
			IsDangerDataReady = false;
			IsFlowDataReady = false;
			IsFlowFieldDataReady = false;
			IsSpectrographDataReady = false;
			if (VFXVisualsRequested || !VFXReuseLastData) IsVFXDataReady = false;

			JobHandle combined = dependency;
			int requiredSize = State.MapWidth * State.MapHeight;

			if (PressureVisualsRequested)
			{
				if (!PressurePixelBuffer.IsCreated || PressurePixelBuffer.Length != requiredSize)
				{
					if (PressurePixelBuffer.IsCreated) PressurePixelBuffer.Dispose();
					PressurePixelBuffer = new NativeArray<Color32>(requiredSize, Allocator.Persistent);
				}
				EnsureScalarBuffers(requiredSize, ref pressureScalarA, ref pressureScalarB, ref pressureValidMask);

				const float AtmosphereLow = 57f;
				const float StandardAtmosphereKpa = 101.325f;
				const float MaxPressureRange = (StandardAtmosphereKpa * 1.5f) - AtmosphereLow;

				var extractJob = new ExtractPressureFieldJob
				{
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					RegionPressureKpa = State.RegionGasComposition.PressureKpa,
					OutPressure = pressureScalarA,
					OutValidMask = pressureValidMask,
					SentinelRegionIndex = State.SentinelRegionIndex,
					AtmosphereLow = AtmosphereLow
				};

				var blurH = new BlurScalarHorizontalJob
				{
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					RegionToRoomIndex = State.RegionStates.RegionToRoomIndex,
					InValues = pressureScalarA,
					ValidMask = pressureValidMask,
					OutValues = pressureScalarB,
					MapWidth = State.MapWidth,
					SentinelRegionIndex = State.SentinelRegionIndex
				};

				var blurV = new BlurScalarVerticalJob
				{
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					RegionToRoomIndex = State.RegionStates.RegionToRoomIndex,
					InValues = pressureScalarB,
					ValidMask = pressureValidMask,
					OutValues = pressureScalarA,
					MapWidth = State.MapWidth,
					MapHeight = State.MapHeight,
					SentinelRegionIndex = State.SentinelRegionIndex
				};

				var lutJob = new ApplyPressureLUTJob
				{
					SmoothedPressure = pressureScalarA,
					ValidMask = pressureValidMask,
					ColorLookupTable = PressureLUT,
					OutPixels = PressurePixelBuffer,
					AtmosphereLow = AtmosphereLow,
					MaxPressureRange = MaxPressureRange,
					UnifiedAlpha = 118
				};

				var h1 = extractJob.ScheduleOrRun(requiredSize, 128, dependency);
				var h2 = blurH.ScheduleOrRun(State.MapHeight, 4, h1);
				var h3 = blurV.ScheduleOrRun(State.MapHeight, 4, h2);
				lastPressureJob = lutJob.ScheduleOrRun(requiredSize, 128, h3);
				combined = JobHandle.CombineDependencies(combined, lastPressureJob);
			}

			if (DangerVisualsRequested && manager.Metabolism?.CellDangerLevels.IsCreated == true)
			{
				if (!DangerPixelBuffer.IsCreated || DangerPixelBuffer.Length != requiredSize)
				{
					if (DangerPixelBuffer.IsCreated) DangerPixelBuffer.Dispose();
					DangerPixelBuffer = new NativeArray<Color32>(requiredSize, Allocator.Persistent);
				}

				var job = new UpdateDangerTexture
				{
					WorldToSimIndex = State.GridLookups.WorldToSimIndex,
					CellDangerLevels = manager.Metabolism.CellDangerLevels,
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					DynRegionOutdoor = State.DynamicRegions.Outdoor,
					RegionDangerLevels = manager.Metabolism.DangerLevels,
					DynamicRegionPoolStart = State.DynamicRegionPoolStart,
					SentinelRegionIndex = State.SentinelRegionIndex,
					RegionStride = manager.Metabolism.CurrentRegionStride,
					ColorLookupTable = DangerLUT,
					OutPixels = DangerPixelBuffer,
					SelectedBatchIdx = SelectedMetabolismBatchIdx,
					Stride = State.Stride,
					SentinelCellIndex = State.SentinelCellIndex
				};

				lastDangerJob = job.ScheduleOrRun(DangerPixelBuffer.Length, 128, dependency);
				combined = JobHandle.CombineDependencies(combined, lastDangerJob);
			}

			if (SpectrographVisualsRequested && SelectedGasId >= 0)
			{
				if (!SpectrographPixelBuffer.IsCreated || SpectrographPixelBuffer.Length != requiredSize)
				{
					if (SpectrographPixelBuffer.IsCreated) SpectrographPixelBuffer.Dispose();
					SpectrographPixelBuffer = new NativeArray<Color32>(requiredSize, Allocator.Persistent);
				}
				EnsureScalarBuffers(requiredSize, ref spectroScalarA, ref spectroScalarB, ref spectroValidMask);

				var extractJob = new ExtractSpectrographFieldJob
				{
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					MolarFractions = State.RegionPhysicsBuffer.MolarFractions,
					OutFraction = spectroScalarA,
					OutValidMask = spectroValidMask,
					SelectedGasId = SelectedGasId,
					Stride = State.RegionStride,
					SentinelRegionIndex = State.SentinelRegionIndex
				};

				var blurH = new BlurScalarHorizontalJob
				{
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					RegionToRoomIndex = State.RegionStates.RegionToRoomIndex,
					InValues = spectroScalarA,
					ValidMask = spectroValidMask,
					OutValues = spectroScalarB,
					MapWidth = State.MapWidth,
					SentinelRegionIndex = State.SentinelRegionIndex
				};

				var blurV = new BlurScalarVerticalJob
				{
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					RegionToRoomIndex = State.RegionStates.RegionToRoomIndex,
					InValues = spectroScalarB,
					ValidMask = spectroValidMask,
					OutValues = spectroScalarA,
					MapWidth = State.MapWidth,
					MapHeight = State.MapHeight,
					SentinelRegionIndex = State.SentinelRegionIndex
				};

				var lutJob = new ApplySpectrographLUTJob
				{
					SmoothedFraction = spectroScalarA,
					ValidMask = spectroValidMask,
					ColorLookupTable = SpectrographLUT,
					OutPixels = SpectrographPixelBuffer
				};

				var h1 = extractJob.ScheduleOrRun(requiredSize, 128, dependency);
				var h2 = blurH.ScheduleOrRun(State.MapHeight, 4, h1);
				var h3 = blurV.ScheduleOrRun(State.MapHeight, 4, h2);
				lastSpectrographJob = lutJob.ScheduleOrRun(requiredSize, 128, h3);
				combined = JobHandle.CombineDependencies(combined, lastSpectrographJob);
			}

			// Always-on high-flux decompression arrows (100k µmol threshold when overlay is off)
			bool runFlowArrows = FlowVisualsRequested || VFXVisualsRequested;
			if (runFlowArrows)
			{
				FlowArrows.Clear();
				var job = new UpdateFlowArrows
				{
					FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
					FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
					FaceType = State.RegionFaceBuffer.FaceType,
					FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
					FaceGasFlux = State.RegionFaceBuffer.FaceGasFlux,
					RegionFaceToCellOffsets = State.RegionFaceBuffer.RegionFaceToCellOffsets,
					RegionFaceToCellCounts = State.RegionFaceBuffer.RegionFaceToCellCounts,
					RegionFaceToCellSimA = State.RegionFaceBuffer.RegionFaceToCellSimA,
					RegionFaceToCellSimB = State.RegionFaceBuffer.RegionFaceToCellSimB,
					FaceDirection = State.RegionFaceBuffer.FaceDirection,
					SimToWorldIndex = State.GridLookups.SimToWorldIndex,
					WorldToSimIndex = State.GridLookups.WorldToSimIndex,
					GasOverlayColor = manager.GasRegistry.GasData.OverlayColor,
					GasMolarMass = manager.GasRegistry.GasData.MolarMass,

					DynFaceRegionA = State.DynamicFaces.RegionA.AsArray(),
					DynFaceRegionB = State.DynamicFaces.RegionB.AsArray(),
					DynFaceType = State.DynamicFaces.Type.AsArray(),
					DynFaceGasPermeability = State.DynamicFaces.GasPermeability.AsArray(),
					DynFaceGasFlux = State.DynamicFaces.GasFlux.AsArray(),
					DynFaceSourceEdge = State.DynamicFaces.SourceEdge.AsArray(),
					CellFaceDirection = State.GridLookups.CellFaceDirection,
					CellFaceCellA = State.GridLookups.CellFaceCellA,
					CellFaceCellB = State.GridLookups.CellFaceCellB,

					RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,

					OutArrows = FlowArrows,
					FaceStride = State.RegionFaceBuffer.FaceStride,
					GasCount = State.GasCount,
					MapWidth = State.MapWidth,
					MapHeight = State.MapHeight,
					SentinelRegionIndex = State.SentinelRegionIndex,
					SentinelCellVolume = Grid.AtmosphereGrid.DefaultCellVolume,
					SentinelCellIndex = State.SentinelCellIndex,
					VisibilityThresholdUMol = 100000f,
					MinPermeabilityThreshold = 0.0001f
				};

				lastFlowJob = job.ScheduleOrRun(dependency);
				combined = JobHandle.CombineDependencies(combined, lastFlowJob);
			}

			// Cell-diffused interior flow field for Pressure Overlay streamlines & staggered chevrons
			if (FlowVisualsRequested)
			{
				EnsureFlowFieldBuffers(requiredSize);
				FlowFieldCells.Clear();
				FlowFieldChevrons.Clear();

				var splatJob = new SplatFlowFieldJob
				{
					FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
					FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
					FaceType = State.RegionFaceBuffer.FaceType,
					FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
					FaceGasFlux = State.RegionFaceBuffer.FaceGasFlux,
					RegionFaceToCellOffsets = State.RegionFaceBuffer.RegionFaceToCellOffsets,
					RegionFaceToCellCounts = State.RegionFaceBuffer.RegionFaceToCellCounts,
					RegionFaceToCellSimA = State.RegionFaceBuffer.RegionFaceToCellSimA,
					RegionFaceToCellSimB = State.RegionFaceBuffer.RegionFaceToCellSimB,
					FaceDirection = State.RegionFaceBuffer.FaceDirection,
					SimToWorldIndex = State.GridLookups.SimToWorldIndex,
					GasOverlayColor = manager.GasRegistry.GasData.OverlayColor,

					DynFaceRegionA = State.DynamicFaces.RegionA.AsArray(),
					DynFaceRegionB = State.DynamicFaces.RegionB.AsArray(),
					DynFaceType = State.DynamicFaces.Type.AsArray(),
					DynFaceGasPermeability = State.DynamicFaces.GasPermeability.AsArray(),
					DynFaceGasFlux = State.DynamicFaces.GasFlux.AsArray(),
					DynFaceSourceEdge = State.DynamicFaces.SourceEdge.AsArray(),
					CellFaceDirection = State.GridLookups.CellFaceDirection,
					CellFaceCellA = State.GridLookups.CellFaceCellA,
					CellFaceCellB = State.GridLookups.CellFaceCellB,

					RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
					CellFanVelocity = manager.FanJetField.CellFanVelocity,
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					RegionPressureKpa = State.RegionGasComposition.PressureKpa,

					OutVel = flowVelA,
					OutColorWeighted = flowColorA,
					OutWeight = flowWeightA,
					ScratchVel = flowVelB,
					ScratchColorWeighted = flowColorB,
					ScratchWeight = flowWeightB,
					FlowBounds = flowBounds,

					FaceStride = State.RegionFaceBuffer.FaceStride,
					GasCount = State.GasCount,
					MapWidth = State.MapWidth,
					MapHeight = State.MapHeight,
					SentinelRegionIndex = State.SentinelRegionIndex,
					SentinelCellVolume = Grid.AtmosphereGrid.DefaultCellVolume,
					SentinelCellIndex = State.SentinelCellIndex,
					VisibilityThresholdUMol = 5000f,
					MinPermeabilityThreshold = 0.0001f,
					DiffusionPadding = FlowDiffusionPasses
				};

				var h = splatJob.ScheduleOrRun(dependency);

				// Even number of ping-pong passes diffuses boundary flux smoothly into room interiors
				// while landing the final result back in buffer A.
				for (int pass = 0; pass < FlowDiffusionPasses; pass++)
				{
					bool aToB = (pass % 2) == 0;
					var diffJob = new DiffuseFlowFieldJob
					{
						WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
						RegionToRoomIndex = State.RegionStates.RegionToRoomIndex,
						InVel = aToB ? flowVelA : flowVelB,
						InColorWeighted = aToB ? flowColorA : flowColorB,
						InWeight = aToB ? flowWeightA : flowWeightB,
						FlowBounds = flowBounds,
						OutVel = aToB ? flowVelB : flowVelA,
						OutColorWeighted = aToB ? flowColorB : flowColorA,
						OutWeight = aToB ? flowWeightB : flowWeightA,
						MapWidth = State.MapWidth,
						MapHeight = State.MapHeight,
						SentinelRegionIndex = State.SentinelRegionIndex
					};
					h = diffJob.ScheduleOrRun(State.MapHeight, 4, h);
				}

				// Final diffused result is in A (FlowDiffusionPasses is even)
				var gatherJob = new GatherFlowFieldSamplesJob
				{
					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					FlowVel = flowVelA,
					FlowColorWeighted = flowColorA,
					FlowWeight = flowWeightA,
					FlowBounds = flowBounds,
					OutFlowCells = FlowFieldCells,
					OutFlowChevrons = FlowFieldChevrons,
					MapWidth = State.MapWidth,
					MapHeight = State.MapHeight,
					MinCellFluxUMol = 350f,
					MinChevronFluxUMol = 2200f
				};

				lastFlowFieldJob = gatherJob.ScheduleOrRun(h);
				combined = JobHandle.CombineDependencies(combined, lastFlowFieldJob);
			}

			if (VFXVisualsRequested)
			{
				StressPoints.Clear();
				ThermalPoints.Clear();
				AmbientGasPoints.Clear();
				PhaseChangePoints.Clear();

				var stressJob = new PrepareStressVFX
				{
					FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
					FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
					FaceMaxPressureDeltaKpa = State.RegionFaceBuffer.FaceMaxPressureDeltaKpa,
					RegionPressureKpa = State.RegionGasComposition.PressureKpa,
					RegionFaceToCellOffsets = State.RegionFaceBuffer.RegionFaceToCellOffsets,
					RegionFaceToCellCounts = State.RegionFaceBuffer.RegionFaceToCellCounts,
					RegionFaceToCellSimA = State.RegionFaceBuffer.RegionFaceToCellSimA,
					RegionFaceToCellSimB = State.RegionFaceBuffer.RegionFaceToCellSimB,
					SimToWorldIndex = State.GridLookups.SimToWorldIndex,
					OutStressPoints = StressPoints,
					FaceCount = State.RegionFaceBuffer.TotalFaceCount,
					MapWidth = State.MapWidth,
					SentinelRegionIndex = State.SentinelRegionIndex,
					SentinelCellIndex = State.SentinelCellIndex
				};

				var thermalJob = new PrepareThermalVFXJob
				{
					TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
					TotalUMoles = State.RegionGasComposition.TotalUMoles,
					RegionToRoomID = State.RegionStates.RegionToRoomID,
					ActiveRegionIndices = State.RegionStates.ActiveIndices.AsArray(),
					RegionMinX = State.RegionStates.MinX,
					RegionMaxX = State.RegionStates.MaxX,
					RegionMinZ = State.RegionStates.MinZ,
					RegionMaxZ = State.RegionStates.MaxZ,
					OutThermalPoints = ThermalPoints,
					ActiveRegionCount = State.RegionStates.ActiveIndices.Length,
					MinGasUMoles = 1_000_000L
				};

				var ambientJob = new PrepareAmbientGasVFXJob
				{
					ActiveRegionIndices = State.RegionStates.ActiveIndices.AsArray(),
					MolarFractions = State.RegionPhysicsBuffer.MolarFractions,
					TotalUMoles = State.RegionGasComposition.TotalUMoles,
					GasInGameColor = manager.GasRegistry.GasData.InGameColor,
					GasMolarMass = manager.GasRegistry.GasData.MolarMass,
					RegionMinX = State.RegionStates.MinX,
					RegionMaxX = State.RegionStates.MaxX,
					RegionMinZ = State.RegionStates.MinZ,
					RegionMaxZ = State.RegionStates.MaxZ,
					OutAmbientPoints = AmbientGasPoints,
					ActiveRegionCount = State.RegionStates.ActiveIndices.Length,
					GasCount = State.GasCount,
					RegionStride = State.RegionStride,
					VisibilityThresholdMoles = 1.0f
				};

				var stressHandle = stressJob.ScheduleOrRun(dependency);
				var thermalHandle = thermalJob.ScheduleOrRun(dependency);
				var ambientHandle = ambientJob.ScheduleOrRun(dependency);

				var phaseChangeJob = new PreparePhaseChangeVFXJob
				{
					ActiveRegionIndices = State.RegionStates.ActiveIndices.AsArray(),
					RegionToRoomID = State.RegionStates.RegionToRoomID,
					SolidUMoles = State.SolidComposition.uMoles,
					PreviousSolidUMoles = State.SolidComposition.PreviousuMoles,
					LiquidUMoles = State.LiquidComposition.uMoles,
					PreviousLiquidUMoles = State.LiquidComposition.PreviousuMoles,
					GasOverlayColor = manager.GasRegistry.GasData.OverlayColor,
					RegionMinX = State.RegionStates.MinX,
					RegionMaxX = State.RegionStates.MaxX,
					RegionMinZ = State.RegionStates.MinZ,
					RegionMaxZ = State.RegionStates.MaxZ,
					OutPhaseChangePoints = PhaseChangePoints,
					ActiveRegionCount = State.RegionStates.ActiveIndices.Length,
					GasCount = State.GasCount,
					RegionStride = State.RegionStride,
					VisibilityThresholdMoles = 0.1f
				};

				var phaseChangeHandle = phaseChangeJob.ScheduleOrRun(dependency);

				lastVFXJob = JobHandles.Combine(stressHandle, thermalHandle, ambientHandle);
				lastVFXJob = JobHandle.CombineDependencies(lastVFXJob, phaseChangeHandle);

				combined = JobHandle.CombineDependencies(combined, lastVFXJob);
			}

			return combined;
		}

		public void FinalizeVisuals()
		{
			if (PressureVisualsRequested) { lastPressureJob.Complete(); IsPressureDataReady = true; }
			if (DangerVisualsRequested) { lastDangerJob.Complete(); IsDangerDataReady = true; }
			if (FlowVisualsRequested || VFXVisualsRequested) { lastFlowJob.Complete(); IsFlowDataReady = true; }
			if (FlowVisualsRequested) { lastFlowFieldJob.Complete(); IsFlowFieldDataReady = true; }
			if (SpectrographVisualsRequested) { lastSpectrographJob.Complete(); IsSpectrographDataReady = true; }
			if (VFXVisualsRequested) { lastVFXJob.Complete(); IsVFXDataReady = true; }
		}

		public void Dispose()
		{
			if (PressurePixelBuffer.IsCreated) PressurePixelBuffer.Dispose();
			if (DangerPixelBuffer.IsCreated) DangerPixelBuffer.Dispose();
			if (SpectrographPixelBuffer.IsCreated) SpectrographPixelBuffer.Dispose();
			if (PressureLUT.IsCreated) PressureLUT.Dispose();
			if (DangerLUT.IsCreated) DangerLUT.Dispose();
			if (SpectrographLUT.IsCreated) SpectrographLUT.Dispose();
			if (FlowArrows.IsCreated) FlowArrows.Dispose();
			if (FlowFieldCells.IsCreated) FlowFieldCells.Dispose();
			if (FlowFieldChevrons.IsCreated) FlowFieldChevrons.Dispose();
			if (StressPoints.IsCreated) StressPoints.Dispose();
			if (ThermalPoints.IsCreated) ThermalPoints.Dispose();
			if (AmbientGasPoints.IsCreated) AmbientGasPoints.Dispose();
			if (PhaseChangePoints.IsCreated) PhaseChangePoints.Dispose();

			if (pressureScalarA.IsCreated) pressureScalarA.Dispose();
			if (pressureScalarB.IsCreated) pressureScalarB.Dispose();
			if (pressureValidMask.IsCreated) pressureValidMask.Dispose();
			if (spectroScalarA.IsCreated) spectroScalarA.Dispose();
			if (spectroScalarB.IsCreated) spectroScalarB.Dispose();
			if (spectroValidMask.IsCreated) spectroValidMask.Dispose();

			if (flowVelA.IsCreated) flowVelA.Dispose();
			if (flowVelB.IsCreated) flowVelB.Dispose();
			if (flowColorA.IsCreated) flowColorA.Dispose();
			if (flowColorB.IsCreated) flowColorB.Dispose();
			if (flowWeightA.IsCreated) flowWeightA.Dispose();
			if (flowWeightB.IsCreated) flowWeightB.Dispose();
			if (flowBounds.IsCreated) flowBounds.Dispose();
		}
	}
}
