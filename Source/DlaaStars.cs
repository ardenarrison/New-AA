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

	// Additive, like the game's star pipeline.
	private static readonly PtrOwner<VkPipelineColorBlendAttachmentState> BlendAttachment = new PtrOwner<VkPipelineColorBlendAttachmentState>(new VkPipelineColorBlendAttachmentState
	{
		BlendEnable = true,
		SrcColorBlendFactor = VkBlendFactor.One,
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
//   delta           tonemapped (scene + stars) - tonemapped scene (DlaaStarDeltaFrag.frag), added by the final pass
//
// Going through the tonemap with the scene keeps the game's look: a bright sky still hides the stars. The atmosphere, clouds and
// rings are not applied to these stars (the game blends them over the scene in compute passes that leave no transmittance behind).
public sealed class DlaaStarOverlay : IDisposable
{
	private readonly RenderTarget _starTarget;

	private readonly RenderTarget _sumTarget;

	private readonly RenderTarget _sumLdrTarget;

	private readonly ScreenspaceRenderer _add;

	private readonly ScreenspaceRenderer _tonemap;

	private readonly ScreenspaceRenderer _delta;

	private readonly VkExtent2D _extent;

	internal DlaaStarOverlay(Renderer renderer, string name, int frameCount, VkExtent2D extent, VkImageView sceneHdrView, VkImageView sceneLdrView, RenderTarget deltaTarget, ShaderReference[] compositeShaders, VkPushConstantRange compositeRange, VkSampler pointSampler)
	{
		_extent = extent;
		_starTarget = AaPasses.CreateTarget(renderer, name + " Stars", extent, DlaaStarPipeline.ColorFormat);
		_sumTarget = AaPasses.CreateTarget(renderer, name + " Scene With Stars", extent, DlaaStarPipeline.ColorFormat);
		_sumLdrTarget = AaPasses.CreateTarget(renderer, name + " Scene With Stars LDR", extent, VkFormat.R8G8B8A8UNorm);

		ShaderReference vertex = ModLibrary.Get<ShaderReference>("TaaVert");
		_add = AaPasses.CreatePass(renderer, _sumTarget, new[] { vertex, ModLibrary.Get<ShaderReference>("DlaaStarAddFrag") }, 2, frameCount, pointSampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
		_add.AddImage(sceneHdrView, VkImageLayout.ShaderReadOnlyOptimal);
		_add.AddImage(_starTarget.ColorImage!.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_add.Build();

		_tonemap = AaPasses.CreatePass(renderer, _sumLdrTarget, compositeShaders, 1, frameCount, pointSampler, compositeRange, false);
		_tonemap.AddImage(_sumTarget.ColorImage!.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_tonemap.Build();

		_delta = AaPasses.CreatePass(renderer, deltaTarget, new[] { vertex, ModLibrary.Get<ShaderReference>("DlaaStarDeltaFrag") }, 2, frameCount, pointSampler, AaPasses.PushRange(VkShaderStageFlags.FragmentBit), true);
		_delta.AddImage(_sumLdrTarget.ColorImage!.ImageView, VkImageLayout.ShaderReadOnlyOptimal);
		_delta.AddImage(sceneLdrView, VkImageLayout.ShaderReadOnlyOptimal);
		_delta.Build();
	}

	// Draws the stars and writes what they add into the delta target. Returns false (and leaves the delta target alone) when there
	// is nothing to draw. The scene colour and the LDR scene must be readable, as they are after the prepare passes.
	internal unsafe bool Draw(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, in CompositeData compositeData, RenderTarget deltaTarget)
	{
		if (!DlaaStarSource.TryGet(out VkBuffer instances, out int count, out float exponent))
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
		commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, DlaaStarPipeline.Pipeline);
		Program.SetViewport(commandBuffer);
		VkDescriptorSet globalSet = GlobalShaderBindings.DescriptorSet(viewport.ShaderSlot);
		commandBuffer.BindDescriptorSets(VkPipelineBindPoint.Graphics, DlaaStarPipeline.Layout, 0, new ReadOnlySpan<VkDescriptorSet>(in globalSet), default);
		DlaaStarPush push = new DlaaStarPush
		{
			ViewProjection = TaaCamera.CurrentViewProjection,
			Observer = new float4(ObserverParsecs(), exponent),
			Screen = new float4(_extent.Width, _extent.Height, (float)_extent.Width / (float)_extent.Height, 0f)
		};
		commandBuffer.PushConstants(DlaaStarPipeline.Layout, VkShaderStageFlags.VertexBit, ByteSize.Zero, push);
		commandBuffer.BindVertexBuffer(0, instances);
		commandBuffer.Draw(10, count, 0, 0);
		commandBuffer.EndRendering();
		commandBuffer.PipelineBarrier2(_starTarget.ColorImage!, ImageBarrierInfo.Presets.SampledReadC);

		AaPasses.BeginCleared(commandBuffer, _sumTarget);
		_add.Render(commandBuffer, frameIndex, AaPasses.PushFor(_extent));
		AaPasses.EndSampled(commandBuffer, _sumTarget);

		AaPasses.BeginCleared(commandBuffer, _sumLdrTarget);
		_tonemap.Render(commandBuffer, frameIndex, compositeData);
		AaPasses.EndSampled(commandBuffer, _sumLdrTarget);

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
		_tonemap.Dispose();
		_add.Dispose();
		_sumLdrTarget.Dispose();
		_sumTarget.Dispose();
		_starTarget.Dispose();
	}
}

// Decides, per frame, whether the game draws the stars into the main viewport's scene or leaves them for the overlay.
internal static class DlaaStarDeferral
{
	private static readonly bool[] Deferred = new bool[16];

	public static bool TryDefer(IViewport viewport)
	{
		int slot = viewport.ShaderSlot;
		if ((uint)slot >= (uint)Deferred.Length || !TemporalAa.IsSelected || !viewport.IsMain() || !DlaaState.CanDrawStars(slot))
		{
			return false;
		}
		Deferred[slot] = true;
		return true;
	}

	public static bool IsDeferred(int slot)
	{
		return (uint)slot < (uint)Deferred.Length && Deferred[slot];
	}

	public static void MarkDrawn(int slot)
	{
		if ((uint)slot < (uint)Deferred.Length)
		{
			Deferred[slot] = false;
		}
	}
}

// The game's star pass. Skipped for the main viewport while the overlay is going to draw the stars after DLAA, FSR or TAA.
[HarmonyPatch(typeof(InstancedStarTechnique), nameof(InstancedStarTechnique.Render))]
internal static class InstancedStarTechniqueRenderPatch
{
	private static bool Prefix(IViewport viewport)
	{
		return !DlaaStarDeferral.TryDefer(viewport);
	}
}
