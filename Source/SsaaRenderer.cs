// Copyright 2026 Arden Arrison. Licensed under the Apache License 2.0 (see LICENSE).
using System;
using System.Collections.Generic;
using System.Reflection;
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
using Render;
using RenderCore;
using RenderCore.Pipelines;

namespace KSA.Mods.NewAA;

// The two SSAA menu entries. They use enum values 10 and 11, which the game's enum does not define.
// The number is samples per pixel, as for MSAA: SSAA 2x renders the scene at 1.41 times the window size per axis (twice the pixels),
// SSAA 4x at twice the window size per axis (four times the pixels).
public static class SsaaAntiAliasing
{
	public const int EnumValueX2 = 10;

	public const int EnumValueX4 = 11;

	public const string LabelX2 = "SSAA 2x";

	public const string LabelX4 = "SSAA 4x";

	public static readonly GameSettings.AntiAliasing MethodX2 = (GameSettings.AntiAliasing)EnumValueX2;

	public static readonly GameSettings.AntiAliasing MethodX4 = (GameSettings.AntiAliasing)EnumValueX4;

	// 2 or 4 when SSAA is the selected method, otherwise 0.
	public static int SelectedSamples
	{
		get
		{
			GameSettings.AntiAliasing method = GameSettings.Current.AntiAliasingMethod;
			if (method == MethodX4)
			{
				return 4;
			}
			return method == MethodX2 ? 2 : 0;
		}
	}

	public static bool IsSelected => SelectedSamples != 0;

	public static string LabelFor(int samples)
	{
		return samples == 4 ? LabelX4 : LabelX2;
	}
}

// Makes the game render its main view at the supersampled size. It uses the game's own mechanism for hi-res screenshots
// (ScreenshotCapture): Renderer.ExtentOverride sets the size every scene target is built at, and a renderer rebuild applies it.
// Everything drawn by ImGui (windows, gauges, markers) stays at the window size, because the game positions it from the window and
// from Camera.ScreenSize, which it keeps at the window size for the main view.
internal static class SsaaResolution
{
	// Rough device memory each extra pixel costs across the game's scene targets. The game's hi-res screenshot uses the same figure.
	private const long BytesPerPixel = 64;

	// Set by the first gameplay frame. Until then (start-up, loading) the game renders at the window size.
	private static bool _inGame;

	private static bool _failed;

	// True while a loading or start-up screen draws a frame on the main thread (see Suspend).
	private static bool _suspended;

	// The size this class last set as the override, or null when it set none.
	private static VkExtent2D? _applied;

	// The supersampled size worked out for the current window size and SSAA choice (memory and GPU limits can lower it).
	private static bool _resolvedValid;

	private static VkExtent2D _resolvedSwapchain;

	private static int _resolvedSamples;

	private static VkExtent2D? _resolved;

	private static int _rebuildRequests;

	// True while the main view renders at a supersampled size.
	public static bool Active => _applied != null;

	public static bool CaptureActive => Program.Instance?.IsScreenshotCaptureActive ?? false;

	// Called at the start of every gameplay frame. Asks the game for a renderer rebuild when the main view's size does not match the
	// SSAA choice: after SSAA is switched on or off, or when the resolved size changed.
	public static void OnPrepareFrame()
	{
		_inGame = true;
		// A gameplay frame never runs inside a loading screen's frame, so nothing can be suspended here.
		_suspended = false;
		if (CaptureActive)
		{
			return;
		}
		Renderer renderer = Program.GetRenderer();
		VkExtent2D? desired = Desired(renderer);
		if (desired == null && _applied == null)
		{
			_rebuildRequests = 0;
			return;
		}
		RenderTarget? offscreen = Program.OffscreenTarget;
		VkExtent2D expected = desired ?? renderer.SwapchainExtent;
		if (SameSize(renderer.ExtentOverride, desired) && offscreen != null && SameSize(offscreen.Extent, expected))
		{
			_rebuildRequests = 0;
			return;
		}
		if (++_rebuildRequests > 3)
		{
			Fail("The game's render size did not follow the SSAA size (" + Describe(expected) + ").");
			return;
		}
		Program.ScheduleRendererRebuild();
	}

	// Sets the renderer's size override for the SSAA choice. Called before every renderer rebuild and after every swapchain rebuild.
	public static void Apply(Renderer renderer)
	{
		if (!_inGame || _suspended || CaptureActive)
		{
			return;
		}
		VkExtent2D? desired = Desired(renderer);
		if (desired == null && _applied == null)
		{
			return; // SSAA is off and the override is not ours (the screenshot sets its own).
		}
		if (!SameSize(desired, _applied))
		{
			VkExtent2D window = renderer.SwapchainExtent;
			Log(desired is VkExtent2D size
				? SsaaAntiAliasing.LabelFor(ResolvedSamples) + ": rendering the scene at " + Describe(size) + " for a " + Describe(window) + " window."
				: "Rendering the scene at the window size again (" + Describe(window) + ").");
		}
		renderer.ExtentOverride = desired;
		_applied = desired;
	}

	// Loading and start-up screens draw with the renderer's extent as their render area, which must not be larger than the window.
	// The game also calls the loading screen's OnFrame from worker threads while it loads in parallel (it returns at once there), so
	// only a call on the main thread suspends. Returns true when this call suspended; only that call resumes.
	public static bool Suspend(Renderer renderer)
	{
		if (_suspended || !Program.IsMainThread())
		{
			return false;
		}
		_suspended = true;
		if (_applied != null && !CaptureActive)
		{
			renderer.ExtentOverride = null;
		}
		return true;
	}

	public static void Resume(Renderer renderer)
	{
		_suspended = false;
		if (_applied != null && !CaptureActive)
		{
			renderer.ExtentOverride = _applied;
		}
	}

	// Turns SSAA off for the session and goes back to the window size.
	public static void Fail(string reason)
	{
		if (_failed)
		{
			return;
		}
		_failed = true;
		Log(reason + " SSAA is off for this session, using no anti aliasing.");
		if (_applied != null && !CaptureActive)
		{
			Program.GetRenderer().ExtentOverride = null;
			Program.ScheduleRendererRebuild();
		}
		_applied = null;
	}

	// UI pixel culling skips scene pixels under opaque UI windows with a tile mask the size of the window. On a supersampled scene
	// the tiles would land in the wrong places and cut holes in it, so it is off while SSAA runs (as the game does for screenshots).
	public static bool UiPixelCulling()
	{
		return GameSettings.UiPixelCulling() && !Active;
	}

	public static void Log(string message)
	{
		DefaultCategory.Log.Info("[SSAA] " + message, "SsaaResolution", "NewAA", 0);
	}

	private static int ResolvedSamples { get; set; }

	private static VkExtent2D? Desired(Renderer renderer)
	{
		int samples = SsaaAntiAliasing.SelectedSamples;
		if (_failed || samples == 0)
		{
			return null;
		}
		VkExtent2D swapchain = renderer.SwapchainExtent;
		if (_resolvedValid && _resolvedSamples == samples && SameSize(_resolvedSwapchain, swapchain))
		{
			return _resolved;
		}
		_resolvedValid = true;
		_resolvedSamples = samples;
		_resolvedSwapchain = swapchain;
		_resolved = Resolve(renderer, swapchain, samples, out int used);
		ResolvedSamples = used;
		return _resolved;
	}

	// The supersampled size for this window, lowered from 4x to 2x (or to none) when the GPU's image size limit or its free video
	// memory would not allow it. The memory check follows the game's hi-res screenshot.
	private static VkExtent2D? Resolve(Renderer renderer, VkExtent2D window, int samples, out int used)
	{
		used = 0;
		if (window.Width <= 0 || window.Height <= 0)
		{
			return null;
		}
		VkPhysicalDeviceLimits limits = renderer.PhysicalDevice.GetProperties().Limits;
		int maxSize = Math.Min(limits.MaxImageDimension2D, Math.Min(limits.MaxFramebufferWidth, limits.MaxFramebufferHeight));
		long free = -1;
		if (renderer.GetDeviceLocalMemoryUsage(out var usage, out var budget) && budget.Bytes > usage.Bytes)
		{
			free = (long)(budget.Bytes - usage.Bytes);
		}
		VkExtent2D current = renderer.Extent;
		long currentPixels = (long)current.Width * current.Height;
		for (int s = samples; s >= 2; s /= 2)
		{
			VkExtent2D size = SizeFor(window, s);
			string label = SsaaAntiAliasing.LabelFor(s);
			if (size.Width > maxSize || size.Height > maxSize)
			{
				Log(label + " needs " + Describe(size) + ", larger than this GPU's limit of " + maxSize + ".");
				continue;
			}
			long extra = ((long)size.Width * size.Height - currentPixels) * BytesPerPixel;
			if (free >= 0 && extra > free * 85 / 100)
			{
				Log(label + " at " + Describe(size) + " needs about " + extra / 1048576 + " MB more video memory, but only about " + free / 1048576 + " MB is free.");
				continue;
			}
			if (s != samples)
			{
				Log("Using " + label + " instead of " + SsaaAntiAliasing.LabelFor(samples) + ".");
			}
			used = s;
			return size;
		}
		Log("SSAA cannot run at a " + Describe(window) + " window on this GPU. Using no anti aliasing.");
		return null;
	}

	private static VkExtent2D SizeFor(VkExtent2D window, int samples)
	{
		double perAxis = samples == 4 ? 2.0 : Math.Sqrt(2.0);
		return new VkExtent2D((int)Math.Round(window.Width * perAxis), (int)Math.Round(window.Height * perAxis));
	}

	private static bool SameSize(VkExtent2D a, VkExtent2D b)
	{
		return a.Width == b.Width && a.Height == b.Height;
	}

	private static bool SameSize(VkExtent2D? a, VkExtent2D? b)
	{
		if (a is VkExtent2D x && b is VkExtent2D y)
		{
			return SameSize(x, y);
		}
		return a == null && b == null;
	}

	private static string Describe(VkExtent2D size)
	{
		return size.Width + " x " + size.Height;
	}
}

// Push constant for SsaaResolveFrag.frag. Layout matches its push_constant block.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SsaaResolveData
{
	// x = scene width / window width, y = scene height / window height, z = scene width, w = scene height
	public float4 Scale;

	// x = display gamma to decode and encode with (SDR), or 0 when the scene is linear (HDR); yzw unused
	public float4 Params;
}

// SSAA for the main view. Passes: tonemap composite at the supersampled size -> box-filter resolve down to the window, drawn as the
// final composite. In SDR the composite target is 8-bit and gamma encoded, as for FXAA and SMAA. With HDR output it is 16-bit float
// and linear, because the game's HDR scene target takes linear light.
public sealed class SsaaRenderer : IDisposable
{
	private const float DefaultGamma = 2.2f;

	private readonly RenderTarget _sceneTarget;

	private readonly ScreenspaceRenderer _composite;

	private readonly ScreenspaceRenderer _resolve;

	private float _gamma;

	public VkExtent2D Extent { get; }

	public bool Hdr { get; }

	public SsaaRenderer(Renderer renderer, string name, int frameCount, RenderTarget offscreenTarget, IRenderPassInfo finalPassInfo, bool hdr, ShaderReference[] compositeShaders, VkPushConstantRange compositeRange, VkSampler pointSampler, ShaderReference[] resolveShaders)
	{
		Extent = offscreenTarget.Extent;
		Hdr = hdr;
		_sceneTarget = AaPasses.CreateTarget(renderer, name + " Scene", Extent, hdr ? VkFormat.R16G16B16A16SFloat : VkFormat.R8G8B8A8UNorm);

		_composite = AaPasses.CreatePass(renderer, _sceneTarget, compositeShaders, 1, frameCount, pointSampler, compositeRange, false);
		_composite.AddImage(offscreenTarget.ColorImage.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_composite.Build();

		VkPushConstantRange resolveRange = new VkPushConstantRange
		{
			StageFlags = VkShaderStageFlags.FragmentBit,
			Offset = ByteSize.Zero,
			Size = ByteSize.Of<SsaaResolveData>()
		};
		// The resolve reads exact texels (texelFetch), so the sampler is unused.
		_resolve = AaPasses.CreatePass(renderer, finalPassInfo, resolveShaders, 1, frameCount, pointSampler, resolveRange, true);
		_resolve.AddImage(_sceneTarget.ColorImage.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_resolve.Build();
	}

	// Mirrors the CMAA2 prepare pass: the tonemap composite, at the supersampled size.
	public void RenderPreparePasses(CommandBuffer commandBuffer, int frameIndex, in CompositeData compositeData)
	{
		bool sdr = compositeData.Output == CompositeOutput.Sdr;
		_gamma = sdr ? (compositeData.TonemapGamma > 0f ? compositeData.TonemapGamma : DefaultGamma) : 0f;
		int2? saved = Program.CompositeViewportSizeOverride;
		Program.CompositeViewportSizeOverride = new int2(Extent.Width, Extent.Height);
		try
		{
			using (commandBuffer.TagRegion(Profiler.GpuTag.Cmaa2LdrComposite))
			{
				AaPasses.BeginCleared(commandBuffer, _sceneTarget);
				_composite.Render(commandBuffer, frameIndex, compositeData);
				AaPasses.EndSampled(commandBuffer, _sceneTarget);
			}
		}
		finally
		{
			Program.CompositeViewportSizeOverride = saved;
		}
	}

	// Mirrors the CMAA2 final blit. Recorded inside the same pass as the original final composite, which covers the window.
	public void RenderFinalBlit(CommandBuffer commandBuffer, int frameIndex, VkExtent2D window)
	{
		SsaaResolveData push = new SsaaResolveData
		{
			Scale = new float4((float)Extent.Width / (float)window.Width, (float)Extent.Height / (float)window.Height, Extent.Width, Extent.Height),
			Params = new float4(_gamma, 0f, 0f, 0f)
		};
		int2? saved = Program.CompositeViewportSizeOverride;
		Program.CompositeViewportSizeOverride = new int2(window.Width, window.Height);
		try
		{
			using (commandBuffer.TagRegion(Profiler.GpuTag.Cmaa2Blit))
			{
				_resolve.Render(commandBuffer, frameIndex, push);
			}
		}
		finally
		{
			Program.CompositeViewportSizeOverride = saved;
		}
	}

	public void Dispose()
	{
		_resolve.Dispose();
		_composite.Dispose();
		_sceneTarget.Dispose();
	}
}

// Owns the SSAA renderer. Returns false from TryPrepare when SSAA can't run, so the original path runs.
internal static class SsaaState
{
	private static readonly Dictionary<int, SsaaRenderer> Renderers = new Dictionary<int, SsaaRenderer>();

	// Viewports whose prepare pass ran this frame. The final pass only runs for those.
	private static readonly HashSet<int> Prepared = new HashSet<int>();

	private static readonly string[] ShaderIds = { "TaaVert", "SsaaResolveFrag" };

	private static ShaderReference[]? _compositeShaders;

	private static ShaderReference[]? _resolveShaders;

	private static VkPushConstantRange _compositeRange;

	private static Func<bool, CompositeOutput, CompositeData>? _compositeData;

	private static bool _sharedReady;

	private static bool _warnedMissing;

	private static bool _disabled;

	private static int2? _savedViewportSize;

	private static bool _viewportOverridden;

	public static bool TryPrepare(CommandBuffer commandBuffer, int shaderSlot, int frameIndex, bool toSwapchain)
	{
		Prepared.Remove(shaderSlot);
		// During a screenshot the game renders at the screenshot's size and composites the window image itself.
		if (_disabled || !SsaaAntiAliasing.IsSelected || SsaaResolution.CaptureActive || !ShadersAvailable())
		{
			return false;
		}
		IViewport? viewport = FxaaState.FindViewport(shaderSlot);
		// Only the main view is supersampled. Secondary views (the game has 128 x 128 crew portraits) take the game's own path.
		if (viewport == null || !viewport.IsMain() || !toSwapchain)
		{
			return false;
		}
		SsaaRenderer? ssaa = GetOrCreate(viewport, shaderSlot);
		if (ssaa == null)
		{
			return false;
		}
		ssaa.RenderPreparePasses(commandBuffer, frameIndex, _compositeData!(toSwapchain, CompositeOutput.HdrLinear));
		Prepared.Add(shaderSlot);
		return true;
	}

	public static bool TryFinal(CommandBuffer commandBuffer, int shaderSlot, int frameIndex)
	{
		if (!SsaaAntiAliasing.IsSelected || !Prepared.Remove(shaderSlot) || !Renderers.TryGetValue(shaderSlot, out SsaaRenderer? ssaa))
		{
			return false;
		}
		ssaa.RenderFinalBlit(commandBuffer, frameIndex, Program.GetRenderer().SwapchainExtent);
		return true;
	}

	// When the main view renders at a supersampled size but another path draws the final composite (SSAA could not run this frame,
	// or the player switched methods and the rebuild back to the window size comes at the end of the frame), that composite is made
	// to cover the window instead of drawing the larger image at its own size. Undone by EndOtherFinal.
	public static void BeginOtherFinal(int shaderSlot, bool toSwapchain)
	{
		if (!SsaaResolution.Active || !toSwapchain || SsaaResolution.CaptureActive || Program.MainViewport.ShaderSlot != shaderSlot)
		{
			return;
		}
		VkExtent2D window = Program.GetRenderer().SwapchainExtent;
		_savedViewportSize = Program.CompositeViewportSizeOverride;
		_viewportOverridden = true;
		Program.CompositeViewportSizeOverride = new int2(window.Width, window.Height);
	}

	public static void EndOtherFinal()
	{
		if (_viewportOverridden)
		{
			Program.CompositeViewportSizeOverride = _savedViewportSize;
			_viewportOverridden = false;
		}
	}

	// Called after every renderer rebuild, when the GPU is idle. The next frame makes a renderer at the new size.
	public static void DisposeAll()
	{
		foreach (SsaaRenderer ssaa in Renderers.Values)
		{
			ssaa.Dispose();
		}
		Renderers.Clear();
		Prepared.Clear();
	}

	private static SsaaRenderer? GetOrCreate(IViewport viewport, int shaderSlot)
	{
		RenderTarget offscreen = viewport.OffscreenTarget;
		VkExtent2D extent = offscreen.Extent;
		bool hdr = HdrOutput.Active;
		if (Renderers.TryGetValue(shaderSlot, out SsaaRenderer? existing))
		{
			if (existing.Extent.Width == extent.Width && existing.Extent.Height == extent.Height && existing.Hdr == hdr)
			{
				return existing;
			}
			existing.Dispose();
			Renderers.Remove(shaderSlot);
		}
		try
		{
			EnsureShared();
			Renderer renderer = Program.GetRenderer();
			// The game's own final target for the main view: the swapchain, or with HDR output its HDR scene target.
			SsaaRenderer created = new SsaaRenderer(renderer, "SSAA Viewport " + shaderSlot, renderer.MaxFramesInFlight, offscreen, Program.HdrPresent, hdr,
				_compositeShaders!, _compositeRange, Program.PointClampedSampler, _resolveShaders!);
			Renderers[shaderSlot] = created;
			VkExtent2D window = renderer.SwapchainExtent;
			bool supersampled = extent.Width > window.Width || extent.Height > window.Height;
			SsaaResolution.Log("Resolve running: scene " + extent.Width + " x " + extent.Height + " -> window " + window.Width + " x " + window.Height
				+ (hdr ? " (HDR)" : "") + (supersampled ? "." : ", not supersampled yet (waiting for the rebuild to the SSAA size)."));
			return created;
		}
		catch (Exception ex)
		{
			_disabled = true;
			SsaaResolution.Fail("SSAA could not be set up: " + ex.Message + ".");
			return null;
		}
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
					SsaaResolution.Fail("Missing shader '" + id + "'.");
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
		_resolveShaders = new ShaderReference[2]
		{
			ModLibrary.Get<ShaderReference>("TaaVert"),
			ModLibrary.Get<ShaderReference>("SsaaResolveFrag")
		};
		object rangeBoxed = AccessTools.Field(typeof(Program), "_compositePushConstantRange").GetValue(Program.Instance) ?? throw new InvalidOperationException("Program._compositePushConstantRange not found");
		_compositeRange = (VkPushConstantRange)rangeBoxed;
		// The composite data the game itself uses (tonemap settings, HDR output mode and brightness).
		MethodInfo getCompositeData = AccessTools.Method(typeof(Program), "GetCompositeData", new[] { typeof(bool), typeof(CompositeOutput) }) ?? throw new InvalidOperationException("Program.GetCompositeData not found");
		_compositeData = AccessTools.MethodDelegate<Func<bool, CompositeOutput, CompositeData>>(getCompositeData, Program.Instance);
		_sharedReady = true;
	}
}

// Applies the SSAA size before every renderer rebuild, and throws the SSAA renderer away after it.
// If the rebuild fails at the supersampled size (for example out of video memory), SSAA is turned off and the rebuild is repeated at
// the window size, as the game does when a hi-res screenshot fails.
[HarmonyPatch(typeof(Program), nameof(Program.RebuildRenderer))]
internal static class SsaaRebuildRendererPatch
{
	private static void Prefix()
	{
		SsaaResolution.Apply(Program.GetRenderer());
	}

	private static void Postfix()
	{
		SsaaState.DisposeAll();
	}

	private static Exception? Finalizer(Exception? __exception, Program __instance)
	{
		if (__exception == null || !SsaaResolution.Active)
		{
			return __exception;
		}
		SsaaResolution.Fail("Rebuilding the renderer at the supersampled size failed (" + __exception.Message + ").");
		try
		{
			__instance.RebuildRenderer(skipSwapchain: true);
			return null;
		}
		catch (Exception retry)
		{
			SsaaResolution.Log("Rebuilding at the window size failed too: " + retry.Message);
			return __exception;
		}
	}
}

// A new swapchain (the window was resized) changes the supersampled size.
[HarmonyPatch(typeof(Renderer), nameof(Renderer.Rebuild))]
internal static class SsaaSwapchainRebuildPatch
{
	private static void Postfix(Renderer __instance)
	{
		if (SsaaResolution.Active)
		{
			SsaaResolution.Apply(__instance);
		}
	}
}

[HarmonyPatch(typeof(Program), "PrepareFrame")]
internal static class SsaaPrepareFramePatch
{
	private static void Prefix()
	{
		SsaaResolution.OnPrepareFrame();
	}
}

// The loading, mod confirmation and system selection screens draw only ImGui, with the renderer's extent as their render area.
[HarmonyPatch]
internal static class SsaaSetupScreenPatch
{
	private static IEnumerable<MethodBase> TargetMethods()
	{
		yield return AccessTools.Method(typeof(Loading), nameof(Loading.OnFrame));
		yield return AccessTools.Method(typeof(SelectSystem), nameof(SelectSystem.OnFrame));
		yield return AccessTools.Method(typeof(ConfirmMods), nameof(ConfirmMods.OnFrame));
	}

	private static void Prefix(out bool __state)
	{
		__state = SsaaResolution.Suspend(Program.GetRenderer());
	}

	private static Exception? Finalizer(Exception? __exception, bool __state)
	{
		if (__state)
		{
			SsaaResolution.Resume(Program.GetRenderer());
		}
		return __exception;
	}
}

// Turns UI pixel culling off while SSAA runs (see SsaaResolution.UiPixelCulling). The call is replaced inside the method that reads it,
// because GameSettings.UiPixelCulling is small enough for the JIT to inline, which would bypass a patch on it.
[HarmonyPatch(typeof(UiCoverageMaskSystem), nameof(UiCoverageMaskSystem.RecordMaskGeneration))]
internal static class SsaaUiCullingPatch
{
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo original = AccessTools.Method(typeof(GameSettings), nameof(GameSettings.UiPixelCulling));
		MethodInfo replacement = AccessTools.Method(typeof(SsaaResolution), nameof(SsaaResolution.UiPixelCulling));
		bool replaced = false;
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.Calls(original))
			{
				instruction.operand = replacement;
				replaced = true;
			}
			yield return instruction;
		}
		if (!replaced)
		{
			SsaaResolution.Log("UiCoverageMaskSystem.RecordMaskGeneration no longer reads GameSettings.UiPixelCulling. With SSAA, turn off UI pixel culling in the graphics settings if the scene shows holes behind UI windows.");
		}
	}
}
