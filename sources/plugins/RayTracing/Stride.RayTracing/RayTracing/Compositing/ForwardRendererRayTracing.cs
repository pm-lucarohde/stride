// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Compositing;
using Stride.Rendering.ComputeEffect;
using Stride.Rendering.Images;

namespace Stride.Rendering.RayTracing;

/// <summary>A forward renderer that keeps a ray tracing scene of the models it renders.</summary>
/// <remarks>On a device without inline ray tracing it renders like <see cref="ForwardRenderer"/> and logs why once.</remarks>
[Display("Forward & ray tracing renderer")]
public class ForwardRendererRayTracing : ForwardRenderer
{
    private const int DebugThreads = 8;
    private static readonly Logger Log = GlobalLogger.GetLogger(nameof(ForwardRendererRayTracing));

    private RayTracingScene scene;
    private ComputeEffectShader hitAlbedoEffect;
    private ImageScaler debugScaler;

    /// <summary>Gets or sets what is drawn over the view to inspect the ray tracing scene.</summary>
    [DefaultValue(RayTracingDebugView.None)]
    public RayTracingDebugView DebugView { get; set; }

    /// <summary>Gets or sets the color of the debug views where a ray hits nothing.</summary>
    public Color4 DebugMissColor { get; set; } = new(0.1f, 0.1f, 0.15f, 1);

    internal RayTracingScene Scene => scene;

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

    protected override void DrawCore(RenderContext context, RenderDrawContext drawContext)
    {
        if (scene is not null && SceneInstance.GetCurrent(context)?.GetProcessor<ModelRenderProcessor>() is { } models)
        {
            var viewPosition = Matrix.Invert(context.RenderView.View).TranslationVector;
            scene.Update(drawContext.CommandList, models.RenderModels.Values, viewPosition, context.RenderSystem.FrameCounter);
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
        scene?.Dispose();
        scene = null;
        base.Destroy();
    }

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
