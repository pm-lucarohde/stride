// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Core;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Tools;
using Spv = Stride.Shaders.Spirv.Tools.Spv;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Inline ray tracing: RaytracingAccelerationStructure, RayDesc and RayQuery&lt;Flags&gt; with its methods, as in HLSL.
/// </summary>
public class RayQueryTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-ray-query");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private const string TraceAll = """
        shader RayQueryAll
        {
            stage stream uint3 DispatchThreadId : SV_DispatchThreadID;
            RaytracingAccelerationStructure Scene;
            RWStructuredBuffer<float4> Hits;

            [numthreads(8, 1, 1)]
            void CSMain()
            {
                RayDesc ray;
                ray.Origin = float3(streams.DispatchThreadId.x, 0, -1);
                ray.TMin = 0;
                ray.Direction = float3(0, 0, 1);
                ray.TMax = 100;

                RayQuery<RAY_FLAG_CULL_BACK_FACING_TRIANGLES | 0x200> query;
                query.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
                while (query.Proceed())
                {
                    if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
                    {
                        float3x4 toWorld = query.CandidateObjectToWorld3x4();
                        float4x3 toObject = query.CandidateWorldToObject4x3();
                        if (query.CandidateTriangleRayT() > toWorld[0][3] + toObject[3][0] && query.CandidateTriangleFrontFace())
                            query.CommitNonOpaqueTriangleHit();
                    }
                    else if (!query.CandidateProceduralPrimitiveNonOpaque())
                        query.CommitProceduralPrimitiveHit(query.RayTMin() + 1);
                    else
                        query.Abort();
                }

                float4 result = 0;
                if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                {
                    float4x3 toWorld = query.CommittedObjectToWorld4x3();
                    float3x4 toObject = query.CommittedWorldToObject3x4();
                    result.xy = query.CommittedTriangleBarycentrics();
                    result.z = query.CommittedRayT() + toWorld[3][0] + toObject[0][3];
                    result.w = query.CommittedInstanceID() + query.CommittedInstanceIndex() + query.CommittedGeometryIndex()
                        + query.CommittedPrimitiveIndex() + query.CommittedInstanceContributionToHitGroupIndex()
                        + query.CandidateInstanceID() + query.CandidateInstanceIndex() + query.CandidateGeometryIndex()
                        + query.CandidatePrimitiveIndex() + query.CandidateInstanceContributionToHitGroupIndex() + query.RayFlags();
                    result.xyz += query.CommittedObjectRayOrigin() + query.CommittedObjectRayDirection() + query.CandidateObjectRayOrigin()
                        + query.CandidateObjectRayDirection() + query.WorldRayOrigin() + query.WorldRayDirection();
                    result.x += query.CommittedTriangleFrontFace() ? 1 : 0;
                }
                Hits[streams.DispatchThreadId.x] = result;
            }
        }
        """;

    [Fact]
    public void EveryMethodCompilesToValidVulkanSpirv()
    {
        var reflection = Mix("RayQueryAll", TraceAll);

        var scene = Assert.Single(reflection.ResourceBindings, binding => binding.Type == EffectParameterType.AccelerationStructure);
        Assert.Equal(EffectParameterClass.ShaderResourceView, scene.Class);
        Assert.Equal("RayQueryAll.Scene", scene.KeyInfo.KeyName);
    }

    // A ray query passed as a method parameter (by pointer, never OpLoad/OpStore) and an acceleration structure parameter
    [Fact]
    public void RayQueryAndAccelerationStructureCanBeMethodParameters()
    {
        Mix("RayQueryParameter", """
            shader RayQueryParameter
            {
                RaytracingAccelerationStructure Scene;
                RWStructuredBuffer<float> Distances;

                static const uint Flags = RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_CLOSEST_HIT_SHADER;

                float Finish(RayQuery<Flags> query)
                {
                    query.Proceed();
                    return query.CommittedStatus() == COMMITTED_NOTHING ? -1 : query.CommittedRayT();
                }

                float Trace(RaytracingAccelerationStructure scene, float3 origin)
                {
                    RayDesc ray = { origin, 0.01, float3(0, -1, 0), 50 };
                    RayQuery<Flags> query;
                    query.TraceRayInline(scene, RAY_FLAG_FORCE_OPAQUE, 1, ray);
                    return Finish(query);
                }

                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    Distances[0] = Trace(Scene, float3(0, 10, 0));
                }
            }
            """);
    }

    [Theory]
    [InlineData("RayQuery<RAY_FLAG_NONE, 1> query;")]
    [InlineData("RayQuery<RAY_FLAG_UNKNOWN> query;")]
    [InlineData("RayQuery<Dynamic> query;")]
    public void RayQueryFlagsMustBeOneConstant(string declaration)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "RayQueryFlags.sdsl"), $$"""
            shader RayQueryFlags
            {
                RaytracingAccelerationStructure Scene;
                uint Dynamic;
                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    {{declaration}}
                }
            }
            """);

        var (ok, log) = TryMix("RayQueryFlags");
        Assert.False(ok);
        Assert.Contains("SDSL0329", log);
    }

    [Theory]
    [InlineData("RayQuery<RAY_FLAG_NONE> BadMember;")]
    [InlineData("groupshared RayQuery<RAY_FLAG_NONE> BadShared;")]
    [InlineData("RayQuery<RAY_FLAG_NONE> BadArray[2];")]
    [InlineData("stream RayQuery<RAY_FLAG_NONE> BadStream;")]
    [InlineData("cbuffer BadBuffer { RayQuery<RAY_FLAG_NONE> BadInBuffer; };")]
    [InlineData("struct Holder { RayQuery<RAY_FLAG_NONE> Query; }; Holder BadHolder;")]
    [InlineData("static RayQuery<RAY_FLAG_CULL_NON_OPAQUE> BadStaticArray[2];")]
    [InlineData("struct StaticHolder { RayQuery<RAY_FLAG_NONE> Query; }; static StaticHolder BadStaticHolder;")]
    public void RayQueryOutsideLocalsAndStaticsReportsSDSL0332(string declaration)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "RayQueryMember.sdsl"), $$"""
            shader RayQueryMember
            {
                {{declaration}}
                [numthreads(1, 1, 1)]
                void CSMain() {}
            }
            """);

        var (ok, log) = TryMix("RayQueryMember");
        Assert.False(ok);
        Assert.Contains("SDSL0332", log);
    }

    [Fact]
    public void InheritedMethodWithRayQueryParameterKeepsFlags()
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "RayQueryParamBase.sdsl"), """
            shader RayQueryParamBase
            {
                float Finish(RayQuery<RAY_FLAG_FORCE_OPAQUE> query)
                {
                    query.Proceed();
                    return query.CommittedStatus() == COMMITTED_NOTHING ? -1 : query.CommittedRayT();
                }
            }
            """);

        File.WriteAllText(Path.Combine(sourceDir.FullName, "RayQueryParamDerived.sdsl"), """
            shader RayQueryParamDerived : RayQueryParamBase
            {
                RaytracingAccelerationStructure Scene;
                RWStructuredBuffer<float> Distances;

                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    RayDesc ray = { float3(0, 10, 0), 0.01, float3(0, -1, 0), 50 };
                    RayQuery<RAY_FLAG_FORCE_OPAQUE> query;
                    query.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
                    Distances[0] = Finish(query);
                }
            }
            """);

        // Precompile base into a file cache so derived loads it through ProcessNameAndTypes
        var (ok, log, bytecode, _) = MixWithFileCache("RayQueryParamBase", "RayQueryParamDerived");
        Assert.True(ok, log);
        var validation = Spv.ValidateBinary(bytecode, targetVulkan: true);
        Assert.True(validation.IsValid, validation.Output);
    }

    [Fact]
    public void MismatchedRayQueryFlagsParameterDoesNotThrowNotImplemented()
    {
        Assert.Equal(int.MaxValue, SpirvBuilder.CanConvertScore(new RayQueryType(1), new RayQueryType(0)));
        Assert.Equal(0, SpirvBuilder.CanConvertScore(new RayQueryType(1), new RayQueryType(1)));

        File.WriteAllText(Path.Combine(sourceDir.FullName, "RayQueryMismatchBase.sdsl"), """
            shader RayQueryMismatchBase
            {
                float Finish(RayQuery<RAY_FLAG_FORCE_OPAQUE> query)
                {
                    query.Proceed();
                    return query.CommittedRayT();
                }
            }
            """);

        File.WriteAllText(Path.Combine(sourceDir.FullName, "RayQueryMismatchDerived.sdsl"), """
            shader RayQueryMismatchDerived : RayQueryMismatchBase
            {
                RaytracingAccelerationStructure Scene;
                RWStructuredBuffer<float> Distances;

                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    RayDesc ray = { float3(0, 10, 0), 0.01, float3(0, -1, 0), 50 };
                    RayQuery<RAY_FLAG_NONE> query;
                    query.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
                    Distances[0] = Finish(query);
                }
            }
            """);

        var (ok, _, _, _) = MixWithFileCache("RayQueryMismatchBase", "RayQueryMismatchDerived");
        Assert.False(ok);
    }

    [Fact]
    public void InheritedStaticRayQueryKeepsTemplateFlags()
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "RayQueryStaticBase.sdsl"), """
            shader RayQueryStaticBase
            {
                static RayQuery<RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> SharedQuery;
            }
            """);

        File.WriteAllText(Path.Combine(sourceDir.FullName, "RayQueryStaticDerived.sdsl"), """
            shader RayQueryStaticDerived : RayQueryStaticBase
            {
                RaytracingAccelerationStructure Scene;
                RWStructuredBuffer<float> Distances;

                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    RayDesc ray = { float3(0, 10, 0), 0.01, float3(0, -1, 0), 50 };
                    SharedQuery.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
                    SharedQuery.Proceed();
                    Distances[0] = SharedQuery.CommittedRayT();
                }
            }
            """);

        var (ok, log, bytecode, _) = MixWithFileCache("RayQueryStaticBase", "RayQueryStaticDerived");
        Assert.True(ok, log);
        var validation = Spv.ValidateBinary(bytecode, targetVulkan: true);
        Assert.True(validation.IsValid, validation.Output);
        var dis = Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name);
        // RAY_FLAG_FORCE_OPAQUE (1) | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH (4) = 5
        Assert.Matches(@"%uint_5\s*=\s*OpConstant\s+%\w+\s+5\b", dis);
        Assert.Matches(@"OpBitwiseOr\s+%\w+\s+%uint_0\s+%uint_5\b", dis);
    }

    private (bool Ok, string Log, byte[] Bytecode, EffectReflection? Reflection) MixWithFileCache(string baseName, string derivedName)
    {
        var cacheDir = Path.Combine(sourceDir.FullName, $"cache_{baseName}_{derivedName}");
        Directory.CreateDirectory(cacheDir);
        using var provider = new FileSystemProvider(null, cacheDir);
        var writeLoader = new CachedShaderLoader(new FileShaderCache(provider), sourceDir.FullName);
        Assert.True(writeLoader.LoadExternalBuffer(baseName, [], out _, out _, out _));

        var readLoader = new CachedShaderLoader(new FileShaderCache(provider), sourceDir.FullName);
        return MixCore(derivedName, readLoader);
    }

    private sealed class CachedShaderLoader(IShaderCache cache, params string[] searchPaths) : ShaderLoaderBase(cache)
    {
        protected override bool ExternalFileExists(string name)
            => searchPaths.Any(p => File.Exists(Path.Combine(p, $"{name}.sdsl")));

        public override bool LoadExternalFileContent(string name, out string filename, out string code, out Stride.Core.Storage.ObjectId hash)
        {
            foreach (var basePath in searchPaths)
            {
                filename = Path.Combine(basePath, $"{name}.sdsl");
                if (!File.Exists(filename))
                    continue;
                var fileData = File.ReadAllBytes(filename);
                hash = Stride.Core.Storage.ObjectId.FromBytes(fileData);
                code = System.Text.Encoding.UTF8.GetString(fileData);
                return true;
            }
            filename = "";
            code = "";
            hash = default;
            return false;
        }
    }

    private EffectReflection Mix(string name, string code)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);
        var (ok, log, bytecode, reflection) = MixCore(name);
        Assert.True(ok, log);
        var validation = Spv.ValidateBinary(bytecode, targetVulkan: true);
        Assert.True(validation.IsValid, validation.Output);
        return reflection!;
    }

    private (bool Ok, string Log) TryMix(string name)
    {
        var (ok, log, _, _) = MixCore(name);
        return (ok, log);
    }

    private (bool Ok, string Log, byte[] Bytecode, EffectReflection? Reflection) MixCore(string name, IExternalShaderLoader? loader = null)
    {
        var mixer = new ShaderMixer(loader ?? new ShaderLoader(sourceDir.FullName));
        var log = new LoggerResult();
        var options = new ShaderMixer.Options(ResourcesRegisterSeparate: false, StripGoogleUserType: true, Direct3DStructuredBufferLayout: true);
        try
        {
            var ok = mixer.MergeSDSL(new ShaderClassSource(name), options, log, out var bytecode, out var reflection, out _, out _);
            return (ok && !log.HasErrors, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)), bytecode.ToArray(), reflection);
        }
        catch (InvalidOperationException e)
        {
            // A shader that doesn't compile stops the mixer with its errors
            return (false, e.Message, [], null);
        }
    }
}
