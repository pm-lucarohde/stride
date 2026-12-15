// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Generic;
using System.ComponentModel;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Compositing;
using Stride.Rendering.ComputeEffect;
using Stride.Rendering.Images;
using Stride.Rendering.Lights;
using Stride.Rendering.RayTracing.SurfelGI;

namespace Stride.Rendering.RayTracing;

/// <summary>A forward renderer that keeps a ray tracing scene of the models it renders, and lights it with surfel GI.</summary>
/// <remarks>On a device without inline ray tracing it renders like <see cref="ForwardRenderer"/> and logs why once.</remarks>
[Display("Forward & ray tracing renderer")]
public class ForwardRendererRayTracing : ForwardRenderer
{
    private const int DebugThreads = 8;
    private static readonly Logger Log = GlobalLogger.GetLogger(nameof(ForwardRendererRayTracing));

    private readonly RayTracingLighting lighting = new();
    private RayTracingScene scene;
    private ProbeClipmap clipmap;
    private ComputeEffectShader hitAlbedoEffect;
    private ImageScaler debugScaler;

    /// <summary>Gets or sets what is drawn over the view to inspect the ray tracing scene.</summary>
    [DefaultValue(RayTracingDebugView.None)]
    public RayTracingDebugView DebugView { get; set; }

    /// <summary>Gets or sets the color of the debug views where a ray hits nothing.</summary>
    public Color4 DebugMissColor { get; set; } = new(0.1f, 0.1f, 0.15f, 1);

    /// <summary>Gets or sets the settings of surfel GI, which <see cref="LightSurfelGI"/> lights read.</summary>
    [DataMember(110)]
    [Display("Surfel GI")]
    public SurfelGISettings GlobalIllumination { get; set; } = new();

    internal RayTracingScene Scene => scene;

    internal ProbeClipmap Clipmap => clipmap;

    protected override void InitializeCore()
    {
        base.InitializeCore();
        if (!RayTracingScene.IsSupported(GraphicsDevice, out var reason))
        {
            Log.Info($"Ray tracing is off: {reason}.");
            return;
        }
        scene = new RayTracingScene(GraphicsDevice);
        hitAlbedoEffect = ToLoadAndUnload(new ComputeEffectShader(Context)
        {
            ShaderSourceName = "RayTracingHitAlbedoDebug",
            ThreadNumbers = new Int3(DebugThreads, DebugThreads, 1),
        });
        debugScaler = ToLoadAndUnload(new ImageScaler());
    }

    protected override void CollectCore(RenderContext context)
    {
        base.CollectCore(context);
        var settings = GlobalIllumination;
        if (scene is null || settings is not { Enabled: true })
        {
            clipmap?.Dispose();
            clipmap = null;
        }
        else
        {
            if (clipmap is not null && !clipmap.Matches(settings))
            {
                clipmap.Dispose();
                clipmap = null;
            }
            clipmap ??= new ProbeClipmap(context, settings);
            // Lights read the placement of the probes when they prepare, before the frame draws
            clipmap.Place(ViewPosition(context));
        }
        ProbeClipmap.SetCurrent(context, clipmap);
    }

    protected override void DrawCore(RenderContext context, RenderDrawContext drawContext)
    {
        if (scene is not null)
        {
            // A scene without models has no model processor, and an empty structure still lets probes see the sky
            var sceneInstance = SceneInstance.GetCurrent(context);
            var models = sceneInstance?.GetProcessor<ModelRenderProcessor>()?.RenderModels.Values;
            scene.Update(drawContext.CommandList, models ?? (IEnumerable<RenderModel>)[], ViewPosition(context), context.RenderSystem.FrameCounter);
            if (clipmap is not null)
            {
                lighting.Update(sceneInstance?.GetProcessor<LightProcessor>()?.Lights);
                clipmap.Update(drawContext, scene, lighting, GlobalIllumination);
            }
        }
        base.DrawCore(context, drawContext);
    }

    protected override void DrawView(RenderContext context, RenderDrawContext drawContext, int eyeIndex, int eyeCount)
    {
        base.DrawView(context, drawContext, eyeIndex, eyeCount);
        if (DebugView == RayTracingDebugView.HitAlbedo && scene?.TopLevel is not null)
            DrawHitAlbedo(context, drawContext);
    }

    protected override void Destroy()
    {
        clipmap?.Dispose();
        clipmap = null;
        scene?.Dispose();
        scene = null;
        base.Destroy();
    }

    private static Vector3 ViewPosition(RenderContext context) => Matrix.Invert(context.RenderView.View).TranslationVector;

    private void DrawHitAlbedo(RenderContext context, RenderDrawContext drawContext)
    {
        var width = viewOutputTarget.ViewWidth;
        var height = viewOutputTarget.ViewHeight;
        var output = context.Allocator.GetTemporaryTexture2D(width, height, PixelFormat.R16G16B16A16_Float, TextureFlags.ShaderResource | TextureFlags.UnorderedAccess);
        try
        {
            var commandList = drawContext.CommandList;
            commandList.ResourceBarrierTransition(output, BarrierLayout.UnorderedAccess);
            scene.SetParameters(hitAlbedoEffect.Parameters);
            hitAlbedoEffect.Parameters.Set(RayTracingHitAlbedoDebugKeys.InverseViewProjection, Matrix.Invert(context.RenderView.ViewProjection));
            hitAlbedoEffect.Parameters.Set(RayTracingHitAlbedoDebugKeys.OutputSize, new Int2(width, height));
            hitAlbedoEffect.Parameters.Set(RayTracingHitAlbedoDebugKeys.MissColor, DebugMissColor);
            hitAlbedoEffect.Parameters.Set(RayTracingHitAlbedoDebugKeys.Output, output);
            hitAlbedoEffect.ThreadGroupCounts = new Int3((width + DebugThreads - 1) / DebugThreads, (height + DebugThreads - 1) / DebugThreads, 1);
            hitAlbedoEffect.Draw(drawContext);
            commandList.ResourceBarrierTransition(output, BarrierLayout.ShaderResource);

            debugScaler.SetInput(output);
            debugScaler.SetOutput(viewOutputTarget);
            debugScaler.Draw(drawContext);
        }
        finally
        {
            context.Allocator.ReleaseReference(output);
        }
    }
}
