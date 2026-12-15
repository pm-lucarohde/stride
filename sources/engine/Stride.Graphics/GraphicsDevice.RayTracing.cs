// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

public partial class GraphicsDevice
{
    /// <summary>Gets the memory a build from <paramref name="inputs"/> needs; only counts, formats and flags are read, buffers can be null.</summary>
    /// <exception cref="NotSupportedException">The device has no hardware ray tracing.</exception>
    public AccelerationStructureBuildSizes GetAccelerationStructureBuildSizes(in AccelerationStructureInputs inputs)
    {
        CheckAccelerationStructureSupport();
        AccelerationStructureValidation.CheckInputs(in inputs, checkBuffers: false);

        return GetAccelerationStructureBuildSizesImpl(in inputs);
    }

    /// <summary>
    ///   Throws when the device can't create or build acceleration structures.
    /// </summary>
    internal void CheckAccelerationStructureSupport()
    {
        if (!HasAccelerationStructures)
            throw new NotSupportedException($"Acceleration structures need hardware ray tracing, which Stride has no support for on this device ({Platform}, {Adapter?.Description}).");
    }

    private unsafe partial AccelerationStructureBuildSizes GetAccelerationStructureBuildSizesImpl(in AccelerationStructureInputs inputs);
}
