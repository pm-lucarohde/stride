// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.CompilerServices;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Opens the viewer as a program: <c>dotnet run -p:RayTracingViewer=true</c>.</summary>
/// <remarks>It has no engine type in its signature, so the module initializer selects the graphics API before the engine loads.</remarks>
internal static class RayTracingViewer
{
    private static void Main() => Run();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run() => RayTracingViewerTest.RunInteractive();
}
