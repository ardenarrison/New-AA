// Copyright 2026 Arden Arrison. Licensed under the Apache License 2.0 (see LICENSE).
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.Logging;
using Brutal.Memory;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using HarmonyLib;
using KSA.Rendering;
using KSA.Rendering.PostProcessing;
using RenderCore;
using RenderCore.Pipelines;

namespace KSA.Mods.NewAA;

// Push constant for DlaaMotionFrag.frag. Layout matches its push_constant block.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct DlaaMotionData
{
	public float4x4 PrevViewProjection;

	public float4x4 InvViewProjection;

	// x = 1/width, y = 1/height, z = width, w = height
	public float4 RtMetrics;

	// xyz = camera translation relative to the followed object, w = total camera motion (0 when still)
	public float4 CameraTranslation;
}

// Starts NVIDIA NGX once, after the GPU check passes. Keeps DLAA off if anything fails, so the game falls back to no anti-aliasing.
internal static class DlaaRuntime
{
	// NGX project ID for New AA (a GUID, as NVIDIA's SDK asks for when no application ID was issued) and the version sent with it.
	private const string ProjectId = "968cb9ed-5fa2-420d-b5c6-52ce9254da73";
	private const string EngineVersion = "1.3.0";

	private static bool _attempted;

	private static bool _ready;

	public static bool IsReady => _ready;

	public static bool EnsureInitialized(Renderer renderer)
	{
		if (_attempted)
		{
			return _ready;
		}
		_attempted = true;

		if (!DlaaSupport.IsCompatible)
		{
			return false;
		}

		string? pluginName = DlaaNative.PluginFileName;
		if (pluginName == null)
		{
			Log("DLAA is built for Windows and Linux only. Using no anti aliasing.");
			return false;
		}
		string modFolder = Path.GetDirectoryName(typeof(DlaaRuntime).Assembly.Location) ?? string.Empty;
		string dllPath = Path.Combine(modFolder, pluginName);
		if (!File.Exists(dllPath))
		{
			Log(pluginName + " not found in the mod folder. DLAA disabled, using no anti aliasing.");
			return false;
		}

		// In the game's profile folder, which StarMap moves into the instance folder when Borea starts the game.
		string dataPath = Path.Combine(KSA.Constants.DocumentsFolderPath, "NewAA", "ngx");
		Directory.CreateDirectory(dataPath);

		try
		{
			DlaaNative.Load(dllPath);
			// Adapter: the engine's native Vulkan handles. If these property names differ in your build, change only these lines.
			VkInstance instance = renderer.Instance;
			VkPhysicalDevice physicalDevice = renderer.PhysicalDevice;
			VkDevice device = renderer.Device.Handle;

			int initResult = DlaaNative.NewAA_NgxInit(ProjectId, EngineVersion, dataPath, NgxSearchFolder(modFolder), instance, physicalDevice, device, EngineGetInstanceProcAddr());
			Log("NGX messages are written to " + Path.Combine(dataPath, "ngx_log.txt"));
			if (initResult != DlaaNative.NgxSuccess)
			{
				Log("NGX initialization failed (result 0x" + initResult.ToString("X") + "). DLAA disabled, using no anti aliasing.");
				return false;
			}
			_ready = DlaaNative.NewAA_DlaaSupported() == 1;
			int statusResult = DlaaNative.NewAA_DlaaStatus(out int available, out int needsDriver, out int minMajor, out int minMinor, out int initResultCode);
			Log("NGX status on " + DlaaSupport.GpuName + ": query 0x" + statusResult.ToString("X")
				+ ", SuperSampling.Available=" + available
				+ ", NeedsUpdatedDriver=" + needsDriver
				+ ", MinDriver=" + minMajor + "." + minMinor
				+ ", FeatureInitResult=0x" + initResultCode.ToString("X"));
			Log(_ready ? "DLAA initialized on " + DlaaSupport.GpuName + "." : "NGX reports DLAA is not available on this device. Using no anti aliasing.");
		}
		catch (Exception ex)
		{
			Log("DLAA initialization threw an exception: " + ex.Message + ". Using no anti aliasing.");
			_ready = false;
		}
		return _ready;
	}

	// The folder NGX searches for the DLSS runtime. NGX on Linux turns its paths into file names in the "C" locale, so it cannot open
	// a file whose path has a non-ASCII character (a localized Documents folder such as ~/Документы): it searches '' instead and DLAA
	// is unavailable. It also resolves symbolic links before it opens the runtime, so a link does not help. For such a mod folder the
	// runtime is copied to a folder with an ASCII path (again only when the mod's copy changes), and NGX searches that.
	private static string NgxSearchFolder(string modFolder)
	{
		if (!OperatingSystem.IsLinux() || IsAscii(modFolder))
		{
			return modFolder;
		}
		const string RuntimePattern = "libnvidia-ngx-dlss.so.*";
		string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "newaa", "dlss-runtime");
		if (!IsAscii(folder))
		{
			Log("The mod folder and " + folder + " both have non-ASCII characters in their paths, which NGX cannot open on Linux. DLAA will be unavailable.");
			return modFolder;
		}
		try
		{
			DirectoryInfo existing = new DirectoryInfo(folder);
			if (existing.LinkTarget != null)
			{
				existing.Delete(); // a link would make the copies below land in whatever it points to
			}
			Directory.CreateDirectory(folder);
			string[] runtimes = Directory.GetFiles(modFolder, RuntimePattern);
			foreach (string old in Directory.GetFiles(folder, RuntimePattern))
			{
				if (!Array.Exists(runtimes, runtime => Path.GetFileName(runtime) == Path.GetFileName(old)))
				{
					File.Delete(old);
				}
			}
			foreach (string runtime in runtimes)
			{
				FileInfo source = new FileInfo(runtime);
				FileInfo copy = new FileInfo(Path.Combine(folder, source.Name));
				if (!copy.Exists || copy.Length != source.Length || copy.LastWriteTimeUtc != source.LastWriteTimeUtc)
				{
					File.Copy(source.FullName, copy.FullName, true);
					File.SetLastWriteTimeUtc(copy.FullName, source.LastWriteTimeUtc);
					Log("The mod folder's path has non-ASCII characters, which NGX cannot open on Linux. Copied " + source.Name + " to " + folder + " for NGX.");
				}
			}
			return folder;
		}
		catch (Exception ex)
		{
			Log("Could not copy the DLSS runtime to " + folder + " (" + ex.Message + "). NGX cannot open the mod folder's non-ASCII path, so DLAA may be unavailable.");
			return modFolder;
		}
	}

	private static bool IsAscii(string text)
	{
		foreach (char c in text)
		{
			if (c > 0x7F)
			{
				return false;
			}
		}
		return true;
	}

	// The engine's vkGetInstanceProcAddr, so NGX uses the same Vulkan loader as the device.
	private static unsafe nint EngineGetInstanceProcAddr()
	{
		return (nint)Vulkan.GetInstanceProcAddr.Invoke;
	}

	private static void Log(string message)
	{
		DefaultCategory.Log.Info("[DLAA] " + message, "DlaaRuntime", "NewAA", 0);
	}
}

// Per-viewport DLAA, FSR and TAA. Passes: tonemap composite -> camera motion vectors -> DLAA (NGX), FSR Native AA or TAA -> copy to final.
// All three resolvers take the same inputs, so everything but the resolve is shared.
// If the resolve fails for a frame, the copy falls back to the LDR scene.
public sealed class DlaaRenderer : IDisposable
{
	private readonly Renderer _renderer;

	private readonly string _name;

	private readonly int _frameCount;

	private readonly VkSampler _linearSampler;

	private readonly ShaderReference[] _copyShaders;

	private readonly ShaderReference[] _combineShaders;

	private readonly IRenderPassInfo _finalPassInfo;

	private readonly RenderTarget _sceneLdrTarget;

	private readonly RenderTarget _motionTarget;

	private readonly RenderImage _output;

	private readonly RenderImage _depth;

	private readonly VkImage _depthImage;

	private readonly VkImageView _depthView;

	private readonly ScreenspaceRenderer _sceneLdrComposite;

	private readonly ScreenspaceRenderer _motionPass;

	private readonly ScreenspaceRenderer _copyFromDlaa;

	private readonly ScreenspaceRenderer _copyFromLdr;

	// Motion vectors of vehicles and celestial bodies, drawn over the camera-only vectors.
	private readonly ScreenspaceRenderer _bodyPass;

	// Orbit lines drawn after DLSS. Null when the overlay could not be built, or for a viewport that is not the main one.
	private readonly DlaaLineOverlay? _overlay;

	private readonly ScreenspaceRenderer? _combineDlaa;

	private readonly ScreenspaceRenderer? _combineLdr;

	// What the stars drawn after anti-aliasing add to the final image (DlaaStars.cs). Every final pass adds it. Cleared to zero on
	// frames where the stars stayed in the scene.
	private readonly RenderTarget _starDelta;

	private bool _starDeltaZero;

	// The stars drawn after DLSS, FSR or TAA. Null when the overlay could not be built, or for a viewport that is not the main one.
	private readonly DlaaStarOverlay? _stars;

	// TAA's buffers and final passes. Made the first time TAA runs, so DLAA and FSR users never allocate them.
	private TaaResolver? _taa;

	private ScreenspaceRenderer? _copyFromTaa;

	private ScreenspaceRenderer? _combineTaa;

	// FSR's copy of the depth as an R32_SFLOAT color image (FsrDepthFrag.frag). The game's depth image is D32_SFLOAT_S8_UINT, and FSR
	// makes its own views of the images it gets with a format it picks from the description, so it must not be given that image.
	// Made the first time FSR runs.
	private RenderTarget? _fsrDepth;

	private ScreenspaceRenderer? _fsrDepthPass;

	// The backend that resolved this frame, so the final pass shows its output.
	private TemporalBackend _frameBackend = TemporalBackend.None;

	private readonly IViewport _viewport;

	private readonly bool _isMain;

	private bool _linesDrawn;

	private int _resetSeen;

	private bool _dlaaFrameOk;

	private int _lastCreateResult = int.MinValue;

	private int _lastEvaluateResult = int.MinValue;

	private long _lastFsrResult = long.MinValue;

	private TemporalBackend _lastBackend = TemporalBackend.None;

	private bool _firstFrame = true;

	public VkExtent2D Extent { get; }

	// True when orbit lines will be drawn by the overlay after DLSS instead of inside the scene.
	public bool OverlayReady => _overlay != null;

	public DlaaRenderer(Renderer renderer, IViewport viewport, string name, int frameCount, RenderImage offscreenDepth, RenderTarget offscreenTarget, IRenderPassInfo finalPassInfo, ShaderReference[] compositeShaders, VkPushConstantRange compositeRange, VkSampler pointSampler, VkSampler linearSampler, ShaderReference[] motionShaders, ShaderReference[] bodyShaders, ShaderReference[] copyShaders, ShaderReference[] combineShaders)
	{
		_renderer = renderer;
		_name = name;
		_frameCount = frameCount;
		_linearSampler = linearSampler;
		_copyShaders = copyShaders;
		_combineShaders = combineShaders;
		_finalPassInfo = finalPassInfo;
		_viewport = viewport;
		_isMain = viewport.IsMain();
		Extent = offscreenTarget.Extent;
		_depth = offscreenDepth;
		_depthImage = offscreenDepth.Image;
		_depthView = offscreenDepth.ImageView;

		_sceneLdrTarget = AaPasses.CreateTarget(renderer, name + " Scene LDR", Extent, VkFormat.R8G8B8A8UNorm);
		_motionTarget = AaPasses.CreateTarget(renderer, name + " Motion", Extent, VkFormat.R16G16SFloat);
		_output = RenderImage.CreateColorStorage(renderer, name + " DLAA Output", Extent, VkFormat.R8G8B8A8UNorm);
		_starDelta = AaPasses.CreateTarget(renderer, name + " Star Delta", Extent, VkFormat.R16G16B16A16SFloat);

		_sceneLdrComposite = AaPasses.CreatePass(renderer, _sceneLdrTarget, compositeShaders, 1, frameCount, pointSampler, compositeRange, false);
		_sceneLdrComposite.AddImage(offscreenTarget.ColorImage.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_sceneLdrComposite.Build();

		VkPushConstantRange motionRange = new VkPushConstantRange
		{
			StageFlags = VkShaderStageFlags.FragmentBit,
			Offset = ByteSize.Zero,
			Size = ByteSize.Of<DlaaMotionData>()
		};
		_motionPass = AaPasses.CreatePass(renderer, _motionTarget, motionShaders, 1, frameCount, linearSampler, motionRange, true);
		_motionPass.AddImage(offscreenDepth.ImageView, VkImageLayout.DepthStencilReadOnlyOptimal);
		_motionPass.Build();

		_copyFromDlaa = AaPasses.CreatePass(renderer, finalPassInfo, copyShaders, 2, frameCount, linearSampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
		_copyFromDlaa.AddImage(_output.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_copyFromDlaa.AddImage(_starDelta.ColorImage.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_copyFromDlaa.Build();

		_copyFromLdr = AaPasses.CreatePass(renderer, finalPassInfo, copyShaders, 2, frameCount, linearSampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
		_copyFromLdr.AddImage(_sceneLdrTarget.ColorImage.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_copyFromLdr.AddImage(_starDelta.ColorImage.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_copyFromLdr.Build();

		VkPushConstantRange bodyRange = new VkPushConstantRange
		{
			StageFlags = VkShaderStageFlags.FragmentBit,
			Offset = ByteSize.Zero,
			Size = ByteSize.Of<DlaaBodyData>()
		};
		_bodyPass = AaPasses.CreatePass(renderer, _motionTarget, bodyShaders, 1, frameCount, linearSampler, bodyRange, true);
		_bodyPass.AddImage(offscreenDepth.ImageView, VkImageLayout.DepthStencilReadOnlyOptimal);
		_bodyPass.Build();

		if (_isMain && DlaaLinePipeline.EnsureBuilt(renderer, VkFormat.R8G8B8A8UNorm, offscreenDepth.Format))
		{
			try
			{
				_overlay = new DlaaLineOverlay(renderer, name, frameCount, Extent, compositeShaders, compositeRange, pointSampler);
				_combineDlaa = CreateCombine(renderer, finalPassInfo, combineShaders, frameCount, linearSampler, _output.ImageView);
				_combineLdr = CreateCombine(renderer, finalPassInfo, combineShaders, frameCount, linearSampler, _sceneLdrTarget.ColorImage.ImageView);
			}
			catch (Exception ex)
			{
				DefaultCategory.Log.Info("[DLAA] Orbit line overlay could not be created, orbit lines stay in the scene: " + ex.Message, "DlaaRenderer", "NewAA", 0);
				_overlay = null;
				_combineDlaa = null;
				_combineLdr = null;
			}
		}

		if (_isMain && DlaaStarPipeline.EnsureBuilt(renderer, offscreenDepth.Format))
		{
			// The distant-body dots go into the same overlay. Without their pipeline they simply stay in the scene.
			DlaaCelestialPipeline.EnsureBuilt(renderer, offscreenDepth.Format);
			try
			{
				_stars = new DlaaStarOverlay(renderer, name, frameCount, Extent, offscreenTarget.ColorImage.ImageView, _starDelta, compositeShaders, compositeRange, pointSampler);
			}
			catch (Exception ex)
			{
				DefaultCategory.Log.Info("[DLAA/FSR/TAA] Star overlay could not be created, stars stay in the scene: " + ex.Message, "DlaaRenderer", "NewAA", 0);
				_stars = null;
			}
		}
	}

	// True when this renderer will draw the sky stars after anti-aliasing.
	public bool StarsReady => _stars != null;

	// Final pass with orbit lines: base image (DLSS output or LDR scene), tonemapped lines, line coverage.
	private ScreenspaceRenderer CreateCombine(Renderer renderer, IRenderPassInfo finalPassInfo, ShaderReference[] combineShaders, int frameCount, VkSampler sampler, VkImageView baseView)
	{
		ScreenspaceRenderer combine = AaPasses.CreatePass(renderer, finalPassInfo, combineShaders, 4, frameCount, sampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
		combine.AddImage(baseView, VkImageLayout.ShaderReadOnlyOptimal);
		combine.AddImage(_overlay!.LineColorView, VkImageLayout.ShaderReadOnlyOptimal);
		combine.AddImage(_overlay.CoverageView, VkImageLayout.ShaderReadOnlyOptimal);
		combine.AddImage(_starDelta.ColorImage.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		combine.Build();
		return combine;
	}

	public void RenderPreparePasses(CommandBuffer commandBuffer, int frameIndex, in CompositeData compositeData, float jitterX, float jitterY, TemporalBackend backend)
	{
		int width = (int)Extent.Width;
		int height = (int)Extent.Height;

		using (commandBuffer.TagRegion(Profiler.GpuTag.Cmaa2LdrComposite))
		{
			AaPasses.BeginCleared(commandBuffer, _sceneLdrTarget);
			_sceneLdrComposite.Render(commandBuffer, frameIndex, compositeData);
			AaPasses.EndSampled(commandBuffer, _sceneLdrTarget);

			DlaaMotionData push = new DlaaMotionData
			{
				PrevViewProjection = TaaCamera.PreviousViewProjection,
				InvViewProjection = TaaCamera.CurrentInverseViewProjection,
				RtMetrics = new float4(1f / (float)width, 1f / (float)height, width, height),
				CameraTranslation = new float4(TaaCamera.CameraTranslation.X, TaaCamera.CameraTranslation.Y, TaaCamera.CameraTranslation.Z, TaaCamera.TotalCameraMotion)
			};
			AaPasses.BeginCleared(commandBuffer, _motionTarget);
			_motionPass.Render(commandBuffer, frameIndex, push);
			if (_isMain)
			{
				// Vehicles and celestial bodies overwrite the camera-only vectors inside their own volume.
				foreach (DlaaBodyMotion body in DlaaBodies.Draws)
				{
					DlaaBodyData bodyPush = new DlaaBodyData
					{
						PrevViewProjection = TaaCamera.PreviousViewProjection,
						InvViewProjection = TaaCamera.CurrentInverseViewProjection,
						Body = body
					};
					_bodyPass.Render(commandBuffer, frameIndex, bodyPush);
				}
			}
			AaPasses.EndSampled(commandBuffer, _motionTarget);
		}

		using (commandBuffer.TagRegion(Profiler.GpuTag.Cmaa2Blit))
		{
			// The history starts over on the first frame, whenever the camera jumped (new followed object, mode switch, huge move),
			// and when the player switches between DLAA, FSR and TAA.
			bool jumped = _resetSeen != TaaCamera.ResetFrameNumber;
			_resetSeen = TaaCamera.ResetFrameNumber;
			bool switched = backend != _lastBackend;
			_lastBackend = backend;
			bool reset = _firstFrame || jumped || switched;
			_frameBackend = backend;
			if (backend == TemporalBackend.Taa)
			{
				_dlaaFrameOk = EvaluateTaa(commandBuffer, frameIndex, jitterX, jitterY, reset);
			}
			else
			{
				// NGX and FSR write the output as a storage image, so it has to be in the storage-write layout first.
				commandBuffer.PipelineBarrier2(_output, ImageBarrierInfo.Presets.StorageWriteC);

				// Adapter: the native command buffer handle. If the property name differs in your build, change only this line.
				VkCommandBuffer nativeCommandBuffer = commandBuffer.Handle;
				_dlaaFrameOk = backend == TemporalBackend.Fsr
					? EvaluateFsr(commandBuffer, frameIndex, nativeCommandBuffer, width, height, jitterX, jitterY, reset)
					: EvaluateDlss(nativeCommandBuffer, width, height, jitterX, jitterY, reset);

				commandBuffer.PipelineBarrier2(_output, ImageBarrierInfo.Presets.SampledReadC);
			}
			_firstFrame = false;
		}

		// The stars, unjittered, after the resolve. Before the orbit lines, which leave the depth in its attachment layout too.
		bool starsDrawn = false;
		if (_stars != null && DlaaStarDeferral.IsDeferred(_viewport.ShaderSlot))
		{
			using (commandBuffer.TagRegion(Profiler.GpuTag.Stars))
			{
				try
				{
					starsDrawn = _stars.Draw(commandBuffer, _viewport, frameIndex, compositeData, _starDelta);
				}
				catch (Exception ex)
				{
					DefaultCategory.Log.Info("[DLAA/FSR/TAA] Star overlay failed: " + ex.Message, "DlaaRenderer", "NewAA", 0);
				}
			}
			DlaaStarDeferral.MarkDrawn(_viewport.ShaderSlot);
		}
		if (starsDrawn)
		{
			_starDeltaZero = false;
		}
		else if (!_starDeltaZero)
		{
			AaPasses.BeginCleared(commandBuffer, _starDelta);
			AaPasses.EndSampled(commandBuffer, _starDelta);
			_starDeltaZero = true;
		}

		_linesDrawn = false;
		if (_overlay != null && DlaaLineDeferral.IsDeferred(_viewport.ShaderSlot))
		{
			using (commandBuffer.TagRegion(Profiler.GpuTag.OrbitLines))
			{
				try
				{
					_linesDrawn = _overlay.Draw(commandBuffer, _viewport, frameIndex, compositeData);
				}
				catch (Exception ex)
				{
					DefaultCategory.Log.Info("[DLAA] Orbit line overlay failed: " + ex.Message, "DlaaRenderer", "NewAA", 0);
				}
			}
			DlaaLineDeferral.MarkDrawn(_viewport.ShaderSlot);
		}
	}

	// DLAA: DLSS at native resolution through the native plugin. The output must already be in the storage-write layout.
	private bool EvaluateDlss(VkCommandBuffer nativeCommandBuffer, int width, int height, float jitterX, float jitterY, bool reset)
	{
		int createResult = DlaaNative.NewAA_DlaaCreate(nativeCommandBuffer, (uint)width, (uint)height);
		int evaluateResult = createResult == DlaaNative.NgxSuccess
			? DlaaNative.NewAA_DlaaEvaluate(
				nativeCommandBuffer,
				_sceneLdrTarget.ColorImage.Image, _sceneLdrTarget.ColorImage.ImageView, VkFormat.R8G8B8A8UNorm,
				_depthImage, _depthView, _depth.Format,
				_motionTarget.ColorImage.Image, _motionTarget.ColorImage.ImageView, VkFormat.R16G16SFloat,
				_output.Image, _output.ImageView, VkFormat.R8G8B8A8UNorm,
				(uint)width, (uint)height,
				jitterX, jitterY,
				(float)width, (float)height,
				reset ? 1 : 0)
			: -1;
		bool ok = createResult == DlaaNative.NgxSuccess && evaluateResult == DlaaNative.NgxSuccess;

		// Log whenever the NGX results change, so the game log shows why DLAA is or isn't running.
		if (createResult != _lastCreateResult || evaluateResult != _lastEvaluateResult)
		{
			_lastCreateResult = createResult;
			_lastEvaluateResult = evaluateResult;
			string outcome = ok ? "DLAA running." : "falling back to no anti aliasing.";
			DefaultCategory.Log.Info("[DLAA] create 0x" + createResult.ToString("X") + ", evaluate 0x" + evaluateResult.ToString("X") + ", " + outcome, "DlaaRenderer", "NewAA", 0);
		}
		return ok;
	}

	// FSR Native AA: AMD's FSR upscaler at a 1.0x ratio, recorded straight into the game's command buffer.
	private bool EvaluateFsr(CommandBuffer commandBuffer, int frameIndex, VkCommandBuffer nativeCommandBuffer, int width, int height, float jitterX, float jitterY, bool reset)
	{
		FsrUpscaler? upscaler = FsrRuntime.Upscaler;
		if (upscaler == null)
		{
			return false;
		}
		if (_fsrDepth == null)
		{
			try
			{
				_fsrDepth = AaPasses.CreateTarget(_renderer, _name + " FSR Depth", Extent, VkFormat.R32SFloat);
				ShaderReference[] depthShaders = { ModLibrary.Get<ShaderReference>("TaaVert"), ModLibrary.Get<ShaderReference>("FsrDepthFrag") };
				_fsrDepthPass = AaPasses.CreatePass(_renderer, _fsrDepth, depthShaders, 1, _frameCount, _linearSampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
				_fsrDepthPass.AddImage(_depthView, VkImageLayout.DepthStencilReadOnlyOptimal);
				_fsrDepthPass.Build();
			}
			catch (Exception ex)
			{
				DisposeFsrDepth();
				FsrRuntime.Disable("The depth copy for FSR could not be set up: " + ex.Message + ".");
				return false;
			}
		}
		uint createResult = upscaler.EnsureContext((uint)width, (uint)height);
		uint dispatchResult = uint.MaxValue;
		if (createResult == FsrNative.ReturnOk)
		{
			// FSR reads every input in SHADER_READ_ONLY_OPTIMAL, which is where EndSampled leaves the copy. The game's depth image stays
			// in its sampled depth layout, untouched by FSR.
			AaPasses.BeginCleared(commandBuffer, _fsrDepth);
			_fsrDepthPass!.Render(commandBuffer, frameIndex, AaPasses.PushFor(Extent));
			AaPasses.EndSampled(commandBuffer, _fsrDepth);
			FsrRuntime.CameraPlanes(Program.GetMainCamera(), out float near, out float far, out float fov);
			dispatchResult = upscaler.Dispatch(
				nativeCommandBuffer.VkHandle,
				_sceneLdrTarget.ColorImage.Image.VkHandle,
				_fsrDepth.ColorImage.Image.VkHandle,
				_motionTarget.ColorImage.Image.VkHandle,
				_output.Image.VkHandle,
				(uint)width, (uint)height,
				jitterX, jitterY,
				reset,
				near, far, fov);
		}
		bool ok = createResult == FsrNative.ReturnOk && dispatchResult == FsrNative.ReturnOk;

		long combined = ((long)createResult << 32) | dispatchResult;
		if (combined != _lastFsrResult)
		{
			_lastFsrResult = combined;
			string dispatchText = createResult == FsrNative.ReturnOk ? dispatchResult.ToString() : "skipped";
			string outcome = ok ? "FSR running (" + upscaler.ProviderName + ")." : "falling back to no anti aliasing.";
			FsrRuntime.Log("create " + createResult + ", dispatch " + dispatchText + ", " + outcome);
		}
		if (createResult != FsrNative.ReturnOk)
		{
			// No FSR version could start at this size. Retrying every frame would only repeat the failure.
			FsrRuntime.Disable("No FSR version could create a context (error " + createResult + ").");
		}
		return ok;
	}

	// TAA: New AA's own resolve (TaaResolver, TaaResolveFrag.frag). Its buffers are made the first time TAA runs at this size.
	private bool EvaluateTaa(CommandBuffer commandBuffer, int frameIndex, float jitterX, float jitterY, bool reset)
	{
		if (_taa == null)
		{
			try
			{
				_taa = new TaaResolver(_renderer, _name, _frameCount, Extent, _linearSampler, _sceneLdrTarget.ColorImage.ImageView, _motionTarget.ColorImage.ImageView, _depthView);
				_copyFromTaa = AaPasses.CreatePass(_renderer, _finalPassInfo, _copyShaders, 2, _frameCount, _linearSampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
				_copyFromTaa.AddImage(_taa.OutputView, VkImageLayout.ShaderReadOnlyOptimal);
				_copyFromTaa.AddImage(_starDelta.ColorImage.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
				_copyFromTaa.Build();
				if (_overlay != null)
				{
					_combineTaa = CreateCombine(_renderer, _finalPassInfo, _combineShaders, _frameCount, _linearSampler, _taa.OutputView);
				}
				TaaRuntime.Log("TAA running at " + Extent.Width + " x " + Extent.Height + ".");
			}
			catch (Exception ex)
			{
				DisposeTaa();
				TaaRuntime.Disable("TAA could not be set up: " + ex.Message + ".");
				return false;
			}
		}
		_taa.Resolve(commandBuffer, frameIndex, jitterX, jitterY, reset);
		return true;
	}

	private void DisposeFsrDepth()
	{
		_fsrDepthPass?.Dispose();
		_fsrDepth?.Dispose();
		_fsrDepthPass = null;
		_fsrDepth = null;
	}

	private void DisposeTaa()
	{
		_combineTaa?.Dispose();
		_copyFromTaa?.Dispose();
		_taa?.Dispose();
		_combineTaa = null;
		_copyFromTaa = null;
		_taa = null;
	}

	public void RenderFinalBlit(CommandBuffer commandBuffer, int frameIndex)
	{
		using (commandBuffer.TagRegion(Profiler.GpuTag.Cmaa2Blit))
		{
			ScreenspaceRenderer copy;
			if (!_dlaaFrameOk)
			{
				copy = _linesDrawn ? _combineLdr! : _copyFromLdr;
			}
			else if (_frameBackend == TemporalBackend.Taa)
			{
				copy = _linesDrawn ? _combineTaa! : _copyFromTaa!;
			}
			else
			{
				copy = _linesDrawn ? _combineDlaa! : _copyFromDlaa;
			}
			copy.Render(commandBuffer, frameIndex, AaPasses.PushFor(Extent));
		}
	}

	public void Dispose()
	{
		DisposeFsrDepth();
		DisposeTaa();
		_combineLdr?.Dispose();
		_combineDlaa?.Dispose();
		_overlay?.Dispose();
		_stars?.Dispose();
		_starDelta.Dispose();
		_bodyPass.Dispose();
		_copyFromLdr.Dispose();
		_copyFromDlaa.Dispose();
		_motionPass.Dispose();
		_sceneLdrComposite.Dispose();
		_output.Dispose();
		_motionTarget.Dispose();
		_sceneLdrTarget.Dispose();
	}
}

// Owns the DLAA/FSR/TAA renderers. Returns false from TryPrepare when the selected method can't run, so the original path runs.
internal static class DlaaState
{
	private static readonly Dictionary<int, DlaaRenderer> Renderers = new Dictionary<int, DlaaRenderer>();

	// Viewports whose prepare pass ran this frame. The final pass only runs for those, so a renderer left over from an earlier frame
	// (for example DLAA's, after switching to an FSR that failed to start) never shows a stale image.
	private static readonly HashSet<int> Prepared = new HashSet<int>();

	private static readonly string[] ShaderIds = { "TaaVert", "DlaaMotionFrag", "DlaaBodyMotionFrag", "DlaaCopyFrag", "DlaaLineVert", "DlaaLineFrag", "DlaaLineCombineFrag" };

	private static ShaderReference[]? _compositeShaders;

	private static VkPushConstantRange _compositeRange;

	private static VkSampler _linearSampler;

	private static bool _sharedReady;

	private static bool _warnedMissing;

	public static bool TryPrepare(CommandBuffer commandBuffer, int shaderSlot, int frameIndex)
	{
		Prepared.Remove(shaderSlot);
		TemporalBackend backend = TemporalAa.Selected;
		if (backend == TemporalBackend.None || !ShadersAvailable())
		{
			return false;
		}
		Renderer renderer = Program.GetRenderer();
		bool runtimeReady = backend switch
		{
			TemporalBackend.Fsr => FsrRuntime.EnsureInitialized(renderer),
			TemporalBackend.Taa => TaaRuntime.IsReady,
			_ => DlaaRuntime.EnsureInitialized(renderer)
		};
		if (!runtimeReady)
		{
			return false;
		}
		IViewport? viewport = FxaaState.FindViewport(shaderSlot);
		if (viewport == null || viewport.OffscreenTarget.DepthImage == null)
		{
			return false;
		}
		// The native plugin owns one DLSS feature. Running it for a second viewport (the game has a 128 x 128 one) made it tear down and
		// rebuild the feature every frame, so nothing ever accumulated. Only the main viewport uses DLAA. Others take the game's own path.
		// FSR keeps one context too, and only the main camera is jittered, so the same rule applies to it and to TAA.
		if (!viewport.IsMain())
		{
			return false;
		}

		DlaaRenderer? dlaa = GetOrCreate(renderer, viewport, shaderSlot);
		if (dlaa == null)
		{
			return false;
		}
		if (viewport.IsMain())
		{
			// Work out how each vehicle and celestial body moved since last frame, for the motion vectors.
			bool jumped = TaaCamera.ResetFrameNumber == TaaCamera.FrameNumber;
			DlaaBodies.Capture(TaaCamera.FrameNumber, Program.GetMainCamera(), jumped, TaaCamera.CameraTranslation);
		}
		commandBuffer.PipelineBarrier2(viewport.OffscreenTarget.DepthImage, ImageBarrierInfo.Presets.DepthSampledReadC);
		dlaa.RenderPreparePasses(commandBuffer, frameIndex, Program.TonemapData, TaaCamera.JitterPixelsX, TaaCamera.JitterPixelsY, backend);
		Prepared.Add(shaderSlot);
		return true;
	}

	// True when this viewport has a renderer that will draw orbit lines after DLSS or FSR.
	public static bool CanDrawLines(int shaderSlot)
	{
		return TemporalAa.IsReady && Renderers.TryGetValue(shaderSlot, out DlaaRenderer? dlaa) && dlaa.OverlayReady;
	}

	// True when this viewport has a renderer that will draw the sky stars after DLSS, FSR or TAA.
	public static bool CanDrawStars(int shaderSlot)
	{
		return TemporalAa.IsReady && Renderers.TryGetValue(shaderSlot, out DlaaRenderer? dlaa) && dlaa.StarsReady;
	}

	public static bool TryFinal(CommandBuffer commandBuffer, int shaderSlot, int frameIndex)
	{
		if (!TemporalAa.IsSelected || !Prepared.Remove(shaderSlot) || !Renderers.TryGetValue(shaderSlot, out DlaaRenderer? dlaa))
		{
			return false;
		}
		dlaa.RenderFinalBlit(commandBuffer, frameIndex);
		return true;
	}

	private static DlaaRenderer? GetOrCreate(Renderer renderer, IViewport viewport, int shaderSlot)
	{
		VkExtent2D extent = viewport.OffscreenTarget.Extent;
		if (Renderers.TryGetValue(shaderSlot, out DlaaRenderer? existing))
		{
			if (existing.Extent.Width == extent.Width && existing.Extent.Height == extent.Height)
			{
				return existing;
			}
			existing.Dispose();
			Renderers.Remove(shaderSlot);
		}
		EnsureShared();
		DlaaRenderer created = new DlaaRenderer(
			renderer,
			viewport,
			"DLAA Viewport " + shaderSlot,
			renderer.MaxFramesInFlight,
			viewport.OffscreenTarget.DepthImage!,
			viewport.OffscreenTarget,
			viewport.CompositeTarget,
			_compositeShaders!,
			_compositeRange,
			Program.PointClampedSampler,
			_linearSampler,
			new ShaderReference[2] { ModLibrary.Get<ShaderReference>("TaaVert"), ModLibrary.Get<ShaderReference>("DlaaMotionFrag") },
			new ShaderReference[2] { ModLibrary.Get<ShaderReference>("TaaVert"), ModLibrary.Get<ShaderReference>("DlaaBodyMotionFrag") },
			new ShaderReference[2] { ModLibrary.Get<ShaderReference>("TaaVert"), ModLibrary.Get<ShaderReference>("DlaaCopyFrag") },
			new ShaderReference[2] { ModLibrary.Get<ShaderReference>("TaaVert"), ModLibrary.Get<ShaderReference>("DlaaLineCombineFrag") });
		Renderers[shaderSlot] = created;
		return created;
	}

	private static bool ShadersAvailable()
	{
		foreach (string id in ShaderIds)
		{
			if (!ModLibrary.TryGet<ShaderReference>(id, out _))
			{
				if (!_warnedMissing)
				{
					_warnedMissing = true;
					DefaultCategory.Log.Info("[DLAA] Missing shader '" + id + "'. Using no anti aliasing.", "DlaaState", "NewAA", 0);
				}
				return false;
			}
		}
		return true;
	}

	private static void EnsureShared()
	{
		if (_sharedReady)
		{
			return;
		}
		_compositeShaders = new ShaderReference[2]
		{
			ModLibrary.Get<ShaderReference>("ScreenspaceVert"),
			ModLibrary.Get<ShaderReference>("CompositeFrag")
		};
		object rangeBoxed = AccessTools.Field(typeof(Program), "_compositePushConstantRange").GetValue(Program.Instance) ?? throw new InvalidOperationException("Program._compositePushConstantRange not found");
		_compositeRange = (VkPushConstantRange)rangeBoxed;
		_linearSampler = Program.GetRenderer().Device.CreateSampler(Presets.Sampler.SamplerLinearClamped, null);
		_sharedReady = true;
	}
}
