// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders.Core;

namespace Stride.Shaders.Parsing.SDSL.AST;

public sealed partial class ShaderMember
{
    /// <summary>Whether a type is a RayQuery or holds one in an array element or a struct member.</summary>
    internal static bool HoldsRayQuery(SymbolType? type) => type switch
    {
        RayQueryType => true,
        ArrayType array => HoldsRayQuery(array.BaseType),
        StructuredType structured => structured.Members.Any(x => HoldsRayQuery(x.Type)),
        _ => false,
    };
}
