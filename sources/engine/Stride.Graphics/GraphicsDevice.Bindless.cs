// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

public partial class GraphicsDevice
{
    private BindlessResources bindlessResources;
    private readonly object bindlessResourcesLock = new();

    /// <summary>The tables of textures and buffers that shaders index with an integer, created on first use.</summary>
    /// <exception cref="NotSupportedException"><see cref="GraphicsDeviceFeatures.BindlessTier"/> is <see cref="BindlessTier.None"/>.</exception>
    public BindlessResources BindlessResources
    {
        get
        {
            lock (bindlessResourcesLock)
            {
                if (bindlessResources != null)
                    return bindlessResources;
                if (Features.BindlessTier == BindlessTier.None)
                    throw new NotSupportedException($"Bindless access is not supported by Stride on this device ({Platform}, {Adapter?.Description}): {Features.GpuBindless.Detail ?? "the backend doesn't implement it"}.");
                return bindlessResources = new BindlessResources(this);
            }
        }
    }

    // Removed indices are reused once the frame fence passed the frame they were removed in
    private void ReleaseRemovedBindlessIndices(ulong completedFrameFence)
    {
        lock (bindlessResourcesLock)
            bindlessResources?.ReleaseRemovedIndices(completedFrameFence);
    }

    private void DestroyBindlessResources()
    {
        lock (bindlessResourcesLock)
        {
            bindlessResources?.Destroy();
            bindlessResources = null;
        }
    }
}
