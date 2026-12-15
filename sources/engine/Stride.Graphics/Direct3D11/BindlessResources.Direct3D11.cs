// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11

using System;

namespace Stride.Graphics;

// No bindless tables on this backend yet: Features.BindlessTier is None, so GraphicsDevice.BindlessResources throws first
public sealed partial class BindlessResources
{
    private partial void InitializeImpl() => throw new NotSupportedException();

    private partial void WriteTextureImpl(int index, Texture texture) => throw new NotSupportedException();

    private partial void WriteBufferImpl(int index, Buffer buffer) => throw new NotSupportedException();

    private partial ulong GetNextFrameFenceImpl() => throw new NotSupportedException();

    private partial void DestroyImpl() { }
}

#endif
