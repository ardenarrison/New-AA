// Copyright 2026 Arden Arrison. Licensed under the Apache License 2.0 (see LICENSE).
using System;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.Logging;
using Brutal.Memory;
using Brutal.Numerics;
using Brutal.Pointers.Extensions;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using HarmonyLib;
using KSA.Rendering;
using KSA.Rendering.PostProcessing;
using RenderCore;
using RenderCore.Pipelines;

namespace KSA.Mods.NewAA;

// Push constant for DlaaStarVert.vert. Layout matches its push_constant block.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct DlaaStarPush
{
	public float4x4 ViewProjection;

	// xyz = observer offset from Sol in parsecs, w = distance brightness exponent (as the game's camera data has them)
	public float4 Observer;

	// x = width, y = height, z = aspect ratio
	public float4 Screen;

	// xy = sub-pixel offset of this draw, in pixels
	public float4 SampleOffset;
}

// The pipeline that draws the game's sky stars after DLAA, FSR or TAA: New AA's vertex shader (unjittered) with the game's own star
// fragment shader, so the stars look the same. One per game, built when the first renderer needs it.
internal static class DlaaStarPipeline
{
	// The colour target the stars are drawn into: HDR, before tonemapping, like the scene.
	public const VkFormat ColorFormat = VkFormat.R16G16B16A16SFloat;

	private static VkPipelineLayout _layout;

	private static VkPipeline _pipeline;

	private static bool _built;

	private static bool _failed;

	// Additive, like the game's star pipeline. No alpha: the target's alpha holds the distant-body dots' coverage.
	private static readonly PtrOwner<VkPipelineColorBlendAttachmentState> BlendAttachment = new PtrOwner<VkPipelineColorBlendAttachmentState>(new VkPipelineColorBlendAttachmentState
	{
		BlendEnable = true,
		SrcColorBlendFactor = VkBlendFactor.One,
		DstColorBlendFactor = VkBlendFactor.One,
		ColorBlendOp = VkBlendOp.Add,
		SrcAlphaBlendFactor = VkBlendFactor.One,
		DstAlphaBlendFactor = VkBlendFactor.One,
		AlphaBlendOp = VkBlendOp.Add,
		ColorWriteMask = (VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit)
	});

	private static readonly PtrOwner<VkPipelineColorBlendStateCreateInfo> BlendState = new PtrOwner<VkPipelineColorBlendStateCreateInfo>(new VkPipelineColorBlendStateCreateInfo
	{
		AttachmentCount = 1,
		Attachments = BlendAttachment
	});

	public static VkPipelineLayout Layout => _layout;

	public static VkPipeline Pipeline => _pipeline;

	public static bool EnsureBuilt(Renderer renderer, VkFormat depthFormat)
	{
		if (_built)
		{
			return true;
		}
		if (_failed)
		{
			return false;
		}
		try
		{
			if (!DlaaStarSource.Available)
			{
				throw new InvalidOperationException("the game's star renderer was not found");
			}
			Build(renderer, depthFormat);
			_built = true;
		}
		catch (Exception ex)
		{
			_failed = true;
			DefaultCategory.Log.Info("[DLAA/FSR/TAA] Star overlay unavailable, stars stay in the scene: " + ex.Message, "EnsureBuilt", "NewAA", 0);
		}
		return _built;
	}

	private unsafe static void Build(Renderer renderer, VkFormat depthFormat)
	{
		ShaderReference vertex = ModLibrary.Get<ShaderReference>("DlaaStarVert");
		ShaderReference fragment = ModLibrary.Get<ShaderReference>("StarFrag");

		// Set 0 is the game's global set: the star fragment shader reads the screen size from its camera data.
		VkPushConstantRange range = new VkPushConstantRange
		{
			StageFlags = VkShaderStageFlags.VertexBit,
			Offset = ByteSize.Zero,
			Size = ByteSize.Of<DlaaStarPush>()
		};
		VkDescriptorSetLayout globalLayout = GlobalShaderBindings.DescriptorSetLayout;
		_layout = renderer.Device.CreatePipelineLayout(new ReadOnlySpan<VkDescriptorSetLayout>(in globalLayout), new ReadOnlySpan<VkPushConstantRange>(in range), null);

		ReadOnlySpan<byte> entry = "main"u8;
		Span<VkPipelineShaderStageCreateInfo> stages = stackalloc VkPipelineShaderStageCreateInfo[2]
		{
			new VkPipelineShaderStageCreateInfo
			{
				Name = entry.AsPointer(),
				Module = vertex.Shader.Value,
				Stage = vertex.Stage
			},
			new VkPipelineShaderStageCreateInfo
			{
				Name = entry.AsPointer(),
				Module = fragment.Shader.Value,
				Stage = fragment.Stage
			}
		};

		// The game's star instances (KSA.SpriteInstance): float3 direction, float inverse parsecs, uint packed colour and scale.
		using VertexInput vertexInput = new VertexInput(1, 3)
			.AddBinding(0, ByteSize.Of<SpriteInstance>(), VkVertexInputRate.Instance)
			.AddAttribute(0, 0, VkFormat.R32G32B32SFloat, ByteSize.Zero)
			.AddAttribute(1, 0, VkFormat.R32SFloat, (ByteSize)12)
			.AddAttribute(2, 0, VkFormat.R32UInt, (ByteSize)16);

		Span<VkPipelineInputAssemblyStateCreateInfo> assembly = stackalloc VkPipelineInputAssemblyStateCreateInfo[1]
		{
			new VkPipelineInputAssemblyStateCreateInfo
			{
				Topology = VkPrimitiveTopology.TriangleFan
			}
		};
		Span<VkPipelineMultisampleStateCreateInfo> multisample = stackalloc VkPipelineMultisampleStateCreateInfo[1]
		{
			new VkPipelineMultisampleStateCreateInfo
			{
				RasterizationSamples = VkSampleCountFlags._1Bit
			}
		};
		Span<VkPipelineRasterizationStateCreateInfo> rasterization = stackalloc VkPipelineRasterizationStateCreateInfo[1]
		{
			new VkPipelineRasterizationStateCreateInfo
			{
				CullMode = VkCullModeFlags.None,
				FrontFace = VkFrontFace.Clockwise,
				PolygonMode = VkPolygonMode.Fill,
				LineWidth = 1f
			}
		};
		Span<VkFormat> colorFormats = stackalloc VkFormat[1] { ColorFormat };
		VkPipelineRenderingCreateInfo rendering = new VkPipelineRenderingCreateInfo();
		rendering.ColorAttachmentCount = 1;
		rendering.ColorAttachmentFormats = colorFormats.AsPointer();
		rendering.DepthAttachmentFormat = depthFormat;
		rendering.StencilAttachmentFormat = VkFormat.Undefined;
		rendering.ViewMask = 0;
		Span<VkPipelineRenderingCreateInfo> renderingSpan = stackalloc VkPipelineRenderingCreateInfo[1] { rendering };

		VkGraphicsPipelineCreateInfo info = new VkGraphicsPipelineCreateInfo();
		info.Layout = _layout;
		info.StageCount = 2;
		info.Stages = stages.AsPointer();
		info.ColorBlendState = BlendState;
		info.DynamicState = renderer.DynamicStateInfo;
		info.DepthStencilState = RenderingPresets.ReverseZDepthStencil.DepthTestNoWrite;
		info.InputAssemblyState = assembly.AsPointer();
		info.MultisampleState = multisample.AsPointer();
		info.RasterizationState = rasterization.AsPointer();
		info.VertexInputState = vertexInput;
		info.ViewportState = renderer.ViewportState;
		info.Next = renderingSpan.AsPointer();
		_pipeline = renderer.Device.CreateGraphicsPipeline(PipelineCaches.Shared, info, null);
	}
}

// The pipeline that draws the game's distant-body dots (other stars, planets, moons and far vehicles, StaticCelestialDistanceRendering)
// after DLAA, FSR or TAA: New AA's vertex shader (unjittered) with the game's own fragment shader. Into the same target as the stars.
internal static class DlaaCelestialPipeline
{
	private static VkPipelineLayout _layout;

	private static VkPipeline _pipeline;

	private static bool _built;

	private static bool _failed;

	// The game alpha-blends the dots over the scene. Several offset draws are averaged here, so the target accumulates the
	// premultiplied colour and the alpha, and DlaaStarAddFrag blends the average over the scene.
	private static readonly PtrOwner<VkPipelineColorBlendAttachmentState> BlendAttachment = new PtrOwner<VkPipelineColorBlendAttachmentState>(new VkPipelineColorBlendAttachmentState
	{
		BlendEnable = true,
		SrcColorBlendFactor = VkBlendFactor.SrcAlpha,
		DstColorBlendFactor = VkBlendFactor.One,
		ColorBlendOp = VkBlendOp.Add,
		SrcAlphaBlendFactor = VkBlendFactor.One,
		DstAlphaBlendFactor = VkBlendFactor.One,
		AlphaBlendOp = VkBlendOp.Add,
		ColorWriteMask = (VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit)
	});

	private static readonly PtrOwner<VkPipelineColorBlendStateCreateInfo> BlendState = new PtrOwner<VkPipelineColorBlendStateCreateInfo>(new VkPipelineColorBlendStateCreateInfo
	{
		AttachmentCount = 1,
		Attachments = BlendAttachment
	});

	public static bool Ready => _built;

	public static VkPipelineLayout Layout => _layout;

	public static VkPipeline Pipeline => _pipeline;

	public static bool EnsureBuilt(Renderer renderer, VkFormat depthFormat)
	{
		if (_built)
		{
			return true;
		}
		if (_failed)
		{
			return false;
		}
		try
		{
			if (!DlaaCelestialSource.Available)
			{
				throw new InvalidOperationException("the game's distant-body renderer was not found");
			}
			Build(renderer, depthFormat);
			_built = true;
		}
		catch (Exception ex)
		{
			_failed = true;
			DefaultCategory.Log.Info("[DLAA/FSR/TAA] Distant-body overlay unavailable, they stay in the scene: " + ex.Message, "EnsureBuilt", "NewAA", 0);
		}
		return _built;
	}

	private unsafe static void Build(Renderer renderer, VkFormat depthFormat)
	{
		ShaderReference vertex = ModLibrary.Get<ShaderReference>("DlaaCelestialVert");
		ShaderReference fragment = ModLibrary.Get<ShaderReference>("StaticCelestialDistanceFrag");

		// Set 0 is the game's global set, set 1 the game's instance storage buffer. Same push range as the stars.
		VkPushConstantRange range = new VkPushConstantRange
		{
			StageFlags = VkShaderStageFlags.VertexBit,
			Offset = ByteSize.Zero,
			Size = ByteSize.Of<DlaaStarPush>()
		};
		Span<VkDescriptorSetLayout> setLayouts = stackalloc VkDescriptorSetLayout[2]
		{
			GlobalShaderBindings.DescriptorSetLayout,
			StaticCelestialDistanceRendering.DescriptorSetLayout
		};
		_layout = renderer.Device.CreatePipelineLayout(setLayouts, new ReadOnlySpan<VkPushConstantRange>(in range), null);

		ReadOnlySpan<byte> entry = "main"u8;
		Span<VkPipelineShaderStageCreateInfo> stages = stackalloc VkPipelineShaderStageCreateInfo[2]
		{
			new VkPipelineShaderStageCreateInfo
			{
				Name = entry.AsPointer(),
				Module = vertex.Shader.Value,
				Stage = vertex.Stage
			},
			new VkPipelineShaderStageCreateInfo
			{
				Name = entry.AsPointer(),
				Module = fragment.Shader.Value,
				Stage = fragment.Stage
			}
		};

		using VertexInput vertexInput = new VertexInput(0, 0);
		Span<VkPipelineInputAssemblyStateCreateInfo> assembly = stackalloc VkPipelineInputAssemblyStateCreateInfo[1]
		{
			new VkPipelineInputAssemblyStateCreateInfo
			{
				Topology = VkPrimitiveTopology.TriangleFan
			}
		};
		Span<VkPipelineMultisampleStateCreateInfo> multisample = stackalloc VkPipelineMultisampleStateCreateInfo[1]
		{
			new VkPipelineMultisampleStateCreateInfo
			{
				RasterizationSamples = VkSampleCountFlags._1Bit
			}
		};
		Span<VkPipelineRasterizationStateCreateInfo> rasterization = stackalloc VkPipelineRasterizationStateCreateInfo[1]
		{
			new VkPipelineRasterizationStateCreateInfo
			{
				CullMode = VkCullModeFlags.None,
				FrontFace = VkFrontFace.Clockwise,
				PolygonMode = VkPolygonMode.Fill,
				LineWidth = 1f
			}
		};
		Span<VkFormat> colorFormats = stackalloc VkFormat[1] { DlaaStarPipeline.ColorFormat };
		VkPipelineRenderingCreateInfo rendering = new VkPipelineRenderingCreateInfo();
		rendering.ColorAttachmentCount = 1;
		rendering.ColorAttachmentFormats = colorFormats.AsPointer();
		rendering.DepthAttachmentFormat = depthFormat;
		rendering.StencilAttachmentFormat = VkFormat.Undefined;
		rendering.ViewMask = 0;
		Span<VkPipelineRenderingCreateInfo> renderingSpan = stackalloc VkPipelineRenderingCreateInfo[1] { rendering };

		// Depth tested against the scene (the fragment shader writes the body's depth at its bright centre), never written: the
		// scene's depth has already been used.
		VkGraphicsPipelineCreateInfo info = new VkGraphicsPipelineCreateInfo();
		info.Layout = _layout;
		info.StageCount = 2;
		info.Stages = stages.AsPointer();
		info.ColorBlendState = BlendState;
		info.DynamicState = renderer.DynamicStateInfo;
		info.DepthStencilState = RenderingPresets.ReverseZDepthStencil.DepthTestNoWrite;
		info.InputAssemblyState = assembly.AsPointer();
		info.MultisampleState = multisample.AsPointer();
		info.RasterizationState = rasterization.AsPointer();
		info.VertexInputState = vertexInput;
		info.ViewportState = renderer.ViewportState;
		info.Next = renderingSpan.AsPointer();
		_pipeline = renderer.Device.CreateGraphicsPipeline(PipelineCaches.Shared, info, null);
	}
}

// The game's per-viewport distant-body instances (StaticCelestialDistanceRendering's private ViewportData), read by reflection.
internal static class DlaaCelestialSource
{
	private static readonly Type? ViewportDataType = AccessTools.Inner(typeof(StaticCelestialDistanceRendering), "ViewportData");

	private static readonly System.Reflection.FieldInfo? LookupField = AccessTools.Field(typeof(StaticCelestialDistanceRendering), "ViewportDataLookup");

	private static readonly System.Reflection.FieldInfo? InstancesField = ViewportDataType == null ? null : AccessTools.Field(ViewportDataType, "InstancesDevice");

	private static readonly System.Reflection.FieldInfo? SetsField = ViewportDataType == null ? null : AccessTools.Field(ViewportDataType, "DescriptorSets");

	private static System.Reflection.PropertyInfo? _countProperty;

	public static bool Available => LookupField != null && InstancesField != null && SetsField != null;

	public static bool TryGet(IViewport viewport, int frameIndex, out VkDescriptorSet set, out int count)
	{
		set = default;
		count = 0;
		if (!Available || LookupField!.GetValue(null) is not System.Collections.IDictionary lookup)
		{
			return false;
		}
		object? data = lookup.Contains(viewport) ? lookup[viewport] : null;
		if (data == null || InstancesField!.GetValue(data) is not Array instances || SetsField!.GetValue(data) is not VkDescriptorSet[] sets
			|| (uint)frameIndex >= (uint)instances.Length || frameIndex >= sets.Length)
		{
			return false;
		}
		object? vector = instances.GetValue(frameIndex);
		if (vector == null)
		{
			return false;
		}
		_countProperty ??= AccessTools.Property(vector.GetType(), "ElementCount");
		if (_countProperty == null)
		{
			return false;
		}
		count = Convert.ToInt32(_countProperty.GetValue(vector));
		set = sets[frameIndex];
		return count > 0;
	}
}

// The game's star renderer and its instance buffer, which New AA draws from.
internal static class DlaaStarSource
{
	private static readonly AccessTools.FieldRef<InstancedStarTechnique, BufferEx>? InstanceBufferRef = TryFieldRef<InstancedStarTechnique, BufferEx>("_instanceBuffer");

	private static readonly System.Reflection.FieldInfo? TechniqueField = AccessTools.Field(typeof(Program), "_starStarTechnique");

	public static bool Available => InstanceBufferRef != null && TechniqueField != null;

	public static InstancedStarTechnique? Technique => TechniqueField?.GetValue(null) as InstancedStarTechnique;

	public static bool TryGet(out VkBuffer buffer, out int count, out float brightnessExponent)
	{
		buffer = default;
		count = 0;
		brightnessExponent = 0f;
		InstancedStarTechnique? technique = Technique;
		if (technique == null || InstanceBufferRef == null)
		{
			return false;
		}
		// The game draws InstanceCount[0] stars from this buffer (the main viewport's list, uploaded by UpdateInstanceBuffer).
		count = technique.InstanceCount[0];
		buffer = InstanceBufferRef(technique).VkBuffer;
		brightnessExponent = technique.BrightnessExponent;
		return count > 0;
	}

	private static AccessTools.FieldRef<T, F>? TryFieldRef<T, F>(string name)
	{
		try
		{
			return AccessTools.Field(typeof(T), name) == null ? null : AccessTools.FieldRefAccess<T, F>(name);
		}
		catch
		{
			return null;
		}
	}
}

// Draws the sky stars for one renderer after DLAA, FSR or TAA. Faint stars are about a pixel wide and a few levels above black, and
// all three resolvers treat them as noise while the camera moves, so they vanished until the camera stopped. Here they are left out
// of the scene and drawn again, unjittered:
//
//   stars target    the stars in HDR, tested against the scene's depth so planets and vehicles still cover them
//   add + tonemap   scene + stars, through the game's own composite pass (DlaaStarAddFrag.frag)
//   delta           tonemapped (scene + stars) - tonemapped scene, both in 16-bit float (DlaaStarDeltaFrag.frag), added by the final pass
//
// Going through the tonemap with the scene keeps the game's look: a bright sky still hides the stars. The atmosphere, clouds and
// rings are not applied to these stars (the game blends them over the scene in compute passes that leave no transmittance behind).
public sealed class DlaaStarOverlay : IDisposable
{
	private readonly RenderTarget _starTarget;

	private readonly RenderTarget _sumTarget;

	private readonly RenderTarget _sumLdrTarget;

	private readonly RenderTarget _sceneTonemappedTarget;

	private readonly ScreenspaceRenderer _add;

	private readonly ScreenspaceRenderer _tonemap;

	private readonly ScreenspaceRenderer _tonemapScene;

	private readonly ScreenspaceRenderer _delta;

	private readonly VkExtent2D _extent;

	// The stars are drawn once per offset and averaged (DlaaStarAddFrag divides by the count, keep them in step). Drawn after
	// anti-aliasing, a faint star is a sprite about a pixel wide whose brightness peaks at its centre, so a single draw sampled only
	// at pixel centres made it jump in brightness or vanish as the camera drifted it across pixels. 8 offsets still left a little
	// flicker, so this is the standard 16x MSAA pattern, in pixels.
	private static readonly float2[] SampleOffsets =
	{
		new float2(1f / 16f, 1f / 16f), new float2(-1f / 16f, -3f / 16f), new float2(-3f / 16f, 2f / 16f), new float2(4f / 16f, -1f / 16f),
		new float2(-5f / 16f, -2f / 16f), new float2(2f / 16f, 5f / 16f), new float2(5f / 16f, 3f / 16f), new float2(3f / 16f, -5f / 16f),
		new float2(-2f / 16f, 6f / 16f), new float2(0f / 16f, -7f / 16f), new float2(-4f / 16f, -6f / 16f), new float2(-6f / 16f, 4f / 16f),
		new float2(-8f / 16f, 0f / 16f), new float2(7f / 16f, -4f / 16f), new float2(6f / 16f, 7f / 16f), new float2(-7f / 16f, -8f / 16f)
	};

	internal DlaaStarOverlay(Renderer renderer, string name, int frameCount, VkExtent2D extent, VkImageView sceneHdrView, RenderTarget deltaTarget, ShaderReference[] compositeShaders, VkPushConstantRange compositeRange, VkSampler pointSampler)
	{
		_extent = extent;
		_starTarget = AaPasses.CreateTarget(renderer, name + " Stars", extent, DlaaStarPipeline.ColorFormat);
		_sumTarget = AaPasses.CreateTarget(renderer, name + " Scene With Stars", extent, DlaaStarPipeline.ColorFormat);
		// Both tonemapped images are 16-bit float, not 8-bit like the LDR scene: a faint star adds only a level or two, and the
		// difference of two rounded 8-bit images flipped by a level from frame to frame as the jittered sky behind it changed.
		_sumLdrTarget = AaPasses.CreateTarget(renderer, name + " Scene With Stars Tonemapped", extent, DlaaStarPipeline.ColorFormat);
		_sceneTonemappedTarget = AaPasses.CreateTarget(renderer, name + " Scene Tonemapped", extent, DlaaStarPipeline.ColorFormat);

		ShaderReference vertex = ModLibrary.Get<ShaderReference>("TaaVert");
		_add = AaPasses.CreatePass(renderer, _sumTarget, new[] { vertex, ModLibrary.Get<ShaderReference>("DlaaStarAddFrag") }, 2, frameCount, pointSampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
		_add.AddImage(sceneHdrView, VkImageLayout.ShaderReadOnlyOptimal);
		_add.AddImage(_starTarget.ColorImage!.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_add.Build();

		_tonemap = AaPasses.CreatePass(renderer, _sumLdrTarget, compositeShaders, 1, frameCount, pointSampler, compositeRange, false);
		_tonemap.AddImage(_sumTarget.ColorImage!.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_tonemap.Build();

		_tonemapScene = AaPasses.CreatePass(renderer, _sceneTonemappedTarget, compositeShaders, 1, frameCount, pointSampler, compositeRange, false);
		_tonemapScene.AddImage(sceneHdrView, VkImageLayout.ShaderReadOnlyOptimal);
		_tonemapScene.Build();

		_delta = AaPasses.CreatePass(renderer, deltaTarget, new[] { vertex, ModLibrary.Get<ShaderReference>("DlaaStarDeltaFrag") }, 2, frameCount, pointSampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
		_delta.AddImage(_sumLdrTarget.ColorImage!.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_delta.AddImage(_sceneTonemappedTarget.ColorImage!.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_delta.Build();
	}

	// Draws the stars and writes what they add into the delta target. Returns false (and leaves the delta target alone) when there
	// is nothing to draw. The scene colour and the LDR scene must be readable, as they are after the prepare passes.
	internal unsafe bool Draw(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, in CompositeData compositeData, RenderTarget deltaTarget)
	{
		int slot = viewport.ShaderSlot;
		VkBuffer instances = default;
		int count = 0;
		float exponent = 0f;
		VkDescriptorSet bodiesSet = default;
		int bodiesCount = 0;
		bool drawStars = DlaaStarDeferral.StarsDeferred(slot) && DlaaStarSource.TryGet(out instances, out count, out exponent);
		int bodiesFrame = DlaaStarDeferral.BodiesFrame(slot);
		bool drawBodies = bodiesFrame >= 0 && DlaaCelestialSource.TryGet(viewport, bodiesFrame, out bodiesSet, out bodiesCount);
		if (!drawStars && !drawBodies)
		{
			return false;
		}

		RenderImage depth = viewport.OffscreenTarget.DepthAttachment!;
		Span<VkBufferMemoryBarrier2> inBuffers = stackalloc VkBufferMemoryBarrier2[1];
		Span<VkImageMemoryBarrier2> inImages = stackalloc VkImageMemoryBarrier2[2];
		BarrierBatch barrierBatch = new BarrierBatch(inBuffers, inImages);
		barrierBatch.Add(_starTarget.ColorAttachment!, ImageBarrierInfo.Presets.ColorAttachmentWrite, 0, inForceBarrier: true);
		barrierBatch.Add(depth, ImageBarrierInfo.Presets.DepthStencilAttachmentReadWrite);
		barrierBatch.SubmitAndFlush(commandBuffer);

		VkClearValue clear = new VkClearValue();
		clear.Color = new VkClearColorValue();
		VkRenderingAttachmentInfo colorAttachment = new VkRenderingAttachmentInfo();
		colorAttachment.ImageView = _starTarget.ColorAttachment!.ImageView;
		colorAttachment.ImageLayout = VkImageLayout.ColorAttachmentOptimal;
		colorAttachment.ResolveMode = VkResolveModeFlags.None;
		colorAttachment.LoadOp = VkAttachmentLoadOp.Clear;
		colorAttachment.StoreOp = VkAttachmentStoreOp.Store;
		colorAttachment.ClearValue = clear;
		VkRenderingAttachmentInfo depthAttachment = new VkRenderingAttachmentInfo();
		depthAttachment.ImageView = depth.ImageView;
		depthAttachment.ImageLayout = VkImageLayout.DepthStencilAttachmentOptimal;
		depthAttachment.ResolveMode = VkResolveModeFlags.None;
		depthAttachment.LoadOp = VkAttachmentLoadOp.Load;
		depthAttachment.StoreOp = VkAttachmentStoreOp.Store;
		VkRenderingInfo renderingInfo = new VkRenderingInfo();
		renderingInfo.RenderArea = new VkRect2D
		{
			Extent = _extent
		};
		renderingInfo.LayerCount = 1;
		renderingInfo.ViewMask = 0;
		renderingInfo.ColorAttachmentCount = 1;
		renderingInfo.ColorAttachments = &colorAttachment;
		renderingInfo.DepthAttachment = &depthAttachment;
		commandBuffer.BeginRendering(in renderingInfo);
		Program.SetViewport(commandBuffer);
		VkDescriptorSet globalSet = GlobalShaderBindings.DescriptorSet(slot);
		DlaaStarPush push = new DlaaStarPush
		{
			ViewProjection = TaaCamera.CurrentViewProjection,
			Observer = drawStars ? new float4(ObserverParsecs(), exponent) : default,
			Screen = new float4(_extent.Width, _extent.Height, (float)_extent.Width / (float)_extent.Height, 0f)
		};
		if (drawStars)
		{
			commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, DlaaStarPipeline.Pipeline);
			commandBuffer.BindDescriptorSets(VkPipelineBindPoint.Graphics, DlaaStarPipeline.Layout, 0, new ReadOnlySpan<VkDescriptorSet>(in globalSet), default);
			commandBuffer.BindVertexBuffer(0, instances);
			foreach (float2 offset in SampleOffsets)
			{
				push.SampleOffset = new float4(offset.X, offset.Y, 0f, 0f);
				commandBuffer.PushConstants(DlaaStarPipeline.Layout, VkShaderStageFlags.VertexBit, ByteSize.Zero, push);
				commandBuffer.Draw(10, count, 0, 0);
			}
		}
		if (drawBodies)
		{
			commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, DlaaCelestialPipeline.Pipeline);
			Span<VkDescriptorSet> bodySets = stackalloc VkDescriptorSet[2] { globalSet, bodiesSet };
			commandBuffer.BindDescriptorSets(VkPipelineBindPoint.Graphics, DlaaCelestialPipeline.Layout, 0, bodySets, default);
			foreach (float2 offset in SampleOffsets)
			{
				push.SampleOffset = new float4(offset.X, offset.Y, 0f, 0f);
				commandBuffer.PushConstants(DlaaCelestialPipeline.Layout, VkShaderStageFlags.VertexBit, ByteSize.Zero, push);
				commandBuffer.Draw(10, bodiesCount, 0, 0);
			}
		}
		commandBuffer.EndRendering();
		commandBuffer.PipelineBarrier2(_starTarget.ColorImage!, ImageBarrierInfo.Presets.SampledReadC);

		AaPasses.BeginCleared(commandBuffer, _sumTarget);
		_add.Render(commandBuffer, frameIndex, AaPasses.PushFor(_extent));
		AaPasses.EndSampled(commandBuffer, _sumTarget);

		AaPasses.BeginCleared(commandBuffer, _sumLdrTarget);
		_tonemap.Render(commandBuffer, frameIndex, compositeData);
		AaPasses.EndSampled(commandBuffer, _sumLdrTarget);

		AaPasses.BeginCleared(commandBuffer, _sceneTonemappedTarget);
		_tonemapScene.Render(commandBuffer, frameIndex, compositeData);
		AaPasses.EndSampled(commandBuffer, _sceneTonemappedTarget);

		AaPasses.BeginCleared(commandBuffer, deltaTarget);
		_delta.Render(commandBuffer, frameIndex, AaPasses.PushFor(_extent));
		AaPasses.EndSampled(commandBuffer, deltaTarget);
		return true;
	}

	// The observer position the game gives its star shader: the camera's ecliptic position in parsecs, or the debug override.
	private static float3 ObserverParsecs()
	{
		double3 parsecs = InstancedStarTechnique.ObserverOverrideParsecs ?? (Program.GetMainCamera().PositionEcl * 3.2407792887121616E-17);
		return float3.Pack(in parsecs);
	}

	public void Dispose()
	{
		_delta.Dispose();
		_tonemapScene.Dispose();
		_tonemap.Dispose();
		_add.Dispose();
		_sceneTonemappedTarget.Dispose();
		_sumLdrTarget.Dispose();
		_sumTarget.Dispose();
		_starTarget.Dispose();
	}
}

// Decides, per frame, whether the game draws the stars and the distant-body dots into the main viewport's scene or leaves them for
// the overlay.
internal static class DlaaStarDeferral
{
	private static readonly bool[] Stars = new bool[16];

	// The frame index the game gave its distant-body pass (its instance buffer is per frame), or -1 when not deferred.
	private static readonly int[] Bodies = { -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1 };

	private static bool CanDefer(IViewport viewport)
	{
		int slot = viewport.ShaderSlot;
		return (uint)slot < (uint)Stars.Length && TemporalAa.IsSelected && viewport.IsMain() && DlaaState.CanDrawStars(slot);
	}

	public static bool TryDeferStars(IViewport viewport)
	{
		if (!CanDefer(viewport))
		{
			return false;
		}
		Stars[viewport.ShaderSlot] = true;
		return true;
	}

	public static bool TryDeferBodies(IViewport viewport, int frameIndex)
	{
		if (!DlaaCelestialPipeline.Ready || !CanDefer(viewport))
		{
			return false;
		}
		Bodies[viewport.ShaderSlot] = frameIndex;
		return true;
	}

	public static bool StarsDeferred(int slot)
	{
		return (uint)slot < (uint)Stars.Length && Stars[slot];
	}

	public static int BodiesFrame(int slot)
	{
		return (uint)slot < (uint)Bodies.Length ? Bodies[slot] : -1;
	}

	public static bool IsDeferred(int slot)
	{
		return StarsDeferred(slot) || BodiesFrame(slot) >= 0;
	}

	public static void MarkDrawn(int slot)
	{
		if ((uint)slot < (uint)Stars.Length)
		{
			Stars[slot] = false;
			Bodies[slot] = -1;
		}
	}
}

// The game's star pass. Skipped for the main viewport while the overlay is going to draw the stars after DLAA, FSR or TAA.
[HarmonyPatch(typeof(InstancedStarTechnique), nameof(InstancedStarTechnique.Render))]
internal static class InstancedStarTechniqueRenderPatch
{
	private static bool Prefix(IViewport viewport)
	{
		return !DlaaStarDeferral.TryDeferStars(viewport);
	}
}

// The game's distant-body dots (other stars, planets, moons, far vehicles). A few pixels wide or less, so DLAA, FSR and TAA made them
// flicker. Skipped for the main viewport while the overlay is going to draw them after the resolve.
[HarmonyPatch(typeof(StaticCelestialDistanceRendering), nameof(StaticCelestialDistanceRendering.Run))]
internal static class StaticCelestialDistanceRunPatch
{
	private static bool Prefix(IViewport inViewport, int inFrameIndex)
	{
		return !DlaaStarDeferral.TryDeferBodies(inViewport, inFrameIndex);
	}
}
