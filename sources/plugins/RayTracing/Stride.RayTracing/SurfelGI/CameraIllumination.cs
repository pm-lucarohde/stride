// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>The probes and surfels around one camera; the eyes of a stereo view share them.</summary>
internal sealed class CameraIllumination : IDisposable
{
    public ProbeClipmap Clipmap;
    public SurfelGIPipeline Surfels;
    public int LastCollectedFrame;
    public int LastProbeFrame = -1;
    public int LastSurfelFrame = -1;

    public void Dispose()
    {
        Surfels?.Dispose();
        Surfels = null;
        Clipmap?.Dispose();
        Clipmap = null;
    }
}
