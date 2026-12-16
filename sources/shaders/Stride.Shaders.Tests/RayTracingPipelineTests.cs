// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Processing.Interfaces;
using Stride.Shaders.Spirv.Tools;
using Spv = Stride.Shaders.Spirv.Tools.Spv;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>Ray tracing pipeline stages, intrinsics, system values, shader records and SDSL0328.</summary>
public class RayTracingPipelineTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-rt-pipeline");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private const string FullLibrary = """
        shader FullRayTracingLibrary
        {
            struct Payload
            {
                float4 Color;
            };

            struct CallParams
            {
                float4 Value;
            };

            struct SphereAttribs
            {
                float3 Normal;
            };

            struct RecordData
            {
                float4 Tint;
            };

            RaytracingAccelerationStructure Scene;
            RWTexture2D<float4> Output;
            [shaderrecord] RecordData Record;

            [shader("raygeneration")]
            void RayGen()
            {
                uint3 idx = DispatchRaysIndex();
                uint3 dims = DispatchRaysDimensions();
                RayDesc ray;
                ray.Origin = float3(float(idx.x) / float(dims.x), float(idx.y) / float(dims.y), 0);
                ray.TMin = 0.001;
                ray.Direction = float3(0, 0, 1);
                ray.TMax = 100;

                Payload payload;
                payload.Color = float4(0, 0, 0, 1);
                TraceRay(Scene, RAY_FLAG_NONE, 0xFF, 0, 1, 0, ray, payload);

                CallParams cp;
                cp.Value = payload.Color;
                CallShader(0, cp);
                Output[idx.xy] = cp.Value;
            }

            [shader("miss")]
            void MissPrimary(inout Payload payload)
            {
                payload.Color = float4(WorldRayOrigin() + WorldRayDirection(), RayTMin());
            }

            [shader("miss")]
            void MissShadow(inout Payload payload)
            {
                payload.Color = float4(1, 1, 1, 1);
            }

            [shader("closesthit")]
            void ClosestHitTriangle(inout Payload payload, in BuiltInTriangleIntersectionAttributes attribs)
            {
                float3x4 o2w = ObjectToWorld3x4();
                float3x4 w2o = WorldToObject3x4();
                float4x3 o2w43 = ObjectToWorld4x3();
                float4x3 w2o43 = WorldToObject4x3();
                float id = float(InstanceID() + InstanceIndex() + GeometryIndex() + PrimitiveIndex() + HitKind() + RayFlags());
                float3 obj = ObjectRayOrigin() + ObjectRayDirection();
                payload.Color = Record.Tint + float4(attribs.barycentrics, RayTCurrent(), id + obj.x + o2w[0].x + w2o[0].x + o2w43[0].x + w2o43[0].x);
            }

            [shader("anyhit")]
            void AnyHitFilter(inout Payload payload, in BuiltInTriangleIntersectionAttributes attribs)
            {
                if (attribs.barycentrics.x < 0.1)
                    IgnoreHit();
                if (attribs.barycentrics.y > 0.9)
                    AcceptHitAndEndSearch();
            }

            [shader("intersection")]
            void IntersectSphere()
            {
                SphereAttribs attr;
                attr.Normal = float3(0, 1, 0);
                ReportHit(1.5, 0, attr);
            }

            [shader("callable")]
            void TintCallable(inout CallParams data)
            {
                data.Value *= 0.5;
            }
        }
        """;

    [Fact]
    public void AllSixStagesAndMultipleEntryPointsValidateAsVulkanSpirv()
    {
        var (reflection, entryPoints, disassembly) = Mix("FullRayTracingLibrary", FullLibrary);

        Assert.Equal(7, entryPoints.Count);
        Assert.Contains(entryPoints, e => e.Name == "RayGen" && e.Stage == ShaderStage.RayGeneration);
        Assert.Contains(entryPoints, e => e.Name == "MissPrimary" && e.Stage == ShaderStage.Miss);
        Assert.Contains(entryPoints, e => e.Name == "MissShadow" && e.Stage == ShaderStage.Miss);
        Assert.Contains(entryPoints, e => e.Name == "ClosestHitTriangle" && e.Stage == ShaderStage.ClosestHit);
        Assert.Contains(entryPoints, e => e.Name == "AnyHitFilter" && e.Stage == ShaderStage.AnyHit);
        Assert.Contains(entryPoints, e => e.Name == "IntersectSphere" && e.Stage == ShaderStage.Intersection);
        Assert.Contains(entryPoints, e => e.Name == "TintCallable" && e.Stage == ShaderStage.Callable);

        Assert.Contains("OpCapability RayTracingKHR", disassembly);
        Assert.Contains("OpExtension \"SPV_KHR_ray_tracing\"", disassembly);
        Assert.DoesNotContain("OpCapability RayQueryKHR", disassembly);
        Assert.Contains("ShaderRecordBufferKHR", disassembly);
        // Shader record buffer is not an effect descriptor binding
        Assert.Equal(["Output", "Scene"], reflection.ResourceBindings.Select(b => b.RawName.Split('_', '.').Last()).Order());
    }

    [Fact]
    public void RecursiveTraceRayAndInheritedBuiltInDeduplicationValidate()
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "RtBase.sdsl"), """
            shader RtBase
            {
                struct Payload { float4 Color; };
                RaytracingAccelerationStructure Scene;
                RWTexture2D<float4> Output;

                uint3 BaseIndex() { return DispatchRaysIndex(); }

                [shader("miss")]
                void Miss(inout Payload p) { p.Color = float4(0, 0, 0, 1); }
            }
            """);

        var derived = """
            shader RtDerived : RtBase
            {
                [shader("raygeneration")]
                void RayGen()
                {
                    uint3 idx = DispatchRaysIndex() + BaseIndex();
                    RayDesc ray = { float3(0, 0, 0), 0.001, float3(0, 0, 1), 100 };
                    Payload p = { float4(0, 0, 0, 0) };
                    TraceRay(Scene, RAY_FLAG_NONE, 0xFF, 0, 1, 0, ray, p);
                    Output[idx.xy] = p.Color;
                }

                [shader("closesthit")]
                void ClosestHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    RayDesc bounce = { WorldRayOrigin(), 0.001, WorldRayDirection(), 50 };
                    Payload child = { float4(0, 0, 0, 0) };
                    TraceRay(Scene, RAY_FLAG_NONE, 0xFF, 0, 1, 0, bounce, child);
                    p.Color = child.Color + float4(a.barycentrics, 0, 1);
                }

                [shader("miss")]
                override void Miss(inout Payload p) { p.Color = float4(1, 0, 0, 1); }
            }
            """;

        var (_, entryPoints, disassembly) = Mix("RtDerived", derived);
        Assert.Equal(3, entryPoints.Count);
        // BuiltIn LaunchIdKHR must be declared only once even though both RtBase and RtDerived call DispatchRaysIndex
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(disassembly, @"OpDecorate %\S+ BuiltIn LaunchIdKHR\b").Count);
    }

    [Fact]
    public void AnyHitCopiesPayloadBackBeforeTerminators()
    {
        const string code = """
            shader RtAnyHitPayload
            {
                struct Payload { float4 Color; };

                [shader("anyhit")]
                void AnyHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    if (a.barycentrics.x < 0.25)
                    {
                        p.Color = float4(0, 1, 0, 1);
                        IgnoreHit();
                    }
                    p.Color = float4(1, 0, 0, 1);
                    AcceptHitAndEndSearch();
                }
            }
            """;

        var (_, _, disassembly) = Mix("RtAnyHitPayload", code);
        // IncomingRayPayloadKHR must be written before both OpIgnoreIntersectionKHR and OpTerminateRayKHR
        Assert.Contains("OpIgnoreIntersectionKHR", disassembly);
        Assert.Contains("OpTerminateRayKHR", disassembly);
        var incomingMatch = System.Text.RegularExpressions.Regex.Match(disassembly, @"%(\S+) = OpVariable %\S+ IncomingRayPayloadKHR");
        Assert.True(incomingMatch.Success);
        var storeCount = System.Text.RegularExpressions.Regex.Matches(disassembly, $@"OpStore %{System.Text.RegularExpressions.Regex.Escape(incomingMatch.Groups[1].Value)}\b").Count;
        Assert.True(storeCount >= 3, $"Expected payload copy-backs before both terminators and wrapper return, got {storeCount}");
    }

    [Fact]
    public void AnyHitHelperCopiesItsPayloadBackBeforeEndingTheHit()
    {
        const string code = """
            shader RtAnyHitHelper
            {
                struct Payload { float4 Color; };

                void Reject(inout Payload q)
                {
                    q.Color = float4(0, 0, 1, 1);
                    IgnoreHit();
                }

                void Check(inout Payload r, float x)
                {
                    r.Color.x = x;
                    if (x < 0.5)
                        Reject(r);
                }

                [shader("anyhit")]
                void AnyHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    p.Color = float4(1, 0, 0, 1);
                    Check(p, a.barycentrics.x);
                }
            }
            """;

        var (_, _, disassembly) = Mix("RtAnyHitHelper", code);
        var incoming = System.Text.RegularExpressions.Regex.Match(disassembly, @"(%\S+) = OpVariable %\S+ IncomingRayPayloadKHR").Groups[1].Value;
        // Each helper writes back its own parameter, which holds its writes, before it ends or may end the hit
        foreach (var helper in new[] { "Reject", "Check" })
        {
            var body = System.Text.RegularExpressions.Regex.Match(disassembly, $@"%[^\s]*{helper}[^\s]* = OpFunction .*?OpFunctionEnd", System.Text.RegularExpressions.RegexOptions.Singleline).Value;
            var parameter = System.Text.RegularExpressions.Regex.Match(body, @"(%\S+) = OpFunctionParameter").Groups[1].Value;
            var loaded = System.Text.RegularExpressions.Regex.Match(body, $@"(%\S+) = OpLoad %\S+ {System.Text.RegularExpressions.Regex.Escape(parameter)}\s*\n\s*OpStore {System.Text.RegularExpressions.Regex.Escape(incoming)} \1\b");
            Assert.True(loaded.Success, $"{helper} must copy its payload parameter back:\n{body}");
        }
    }

    [Fact]
    public void AnyHitShadersShareTheirPayloadVariableAndHelper()
    {
        const string code = """
            shader RtAnyHitShared
            {
                struct Payload { float4 Color; };

                void Reject(inout Payload q)
                {
                    q.Color = float4(0, 0, 1, 1);
                    IgnoreHit();
                }

                [shader("anyhit")]
                void FirstAnyHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a) { Reject(p); }

                [shader("anyhit")]
                void SecondAnyHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a) { Reject(p); }
            }
            """;

        var (_, _, disassembly) = Mix("RtAnyHitShared", code);
        // Both stages list the one payload variable, which the shared helper writes back
        var incoming = System.Text.RegularExpressions.Regex.Matches(disassembly, @"(%\S+) = OpVariable %\S+ IncomingRayPayloadKHR");
        Assert.Single(incoming);
        var entryPointLines = System.Text.RegularExpressions.Regex.Matches(disassembly, @"OpEntryPoint AnyHitKHR .*");
        Assert.Equal(2, entryPointLines.Count);
        Assert.All(entryPointLines, line => Assert.Matches($@"{System.Text.RegularExpressions.Regex.Escape(incoming[0].Groups[1].Value)}\b", line.Value));
        var reject = System.Text.RegularExpressions.Regex.Match(disassembly, @"%\S*Reject = OpFunction .*?OpFunctionEnd", System.Text.RegularExpressions.RegexOptions.Singleline).Value;
        Assert.Contains($"OpStore {incoming[0].Groups[1].Value} ", reject);
    }

    [Fact]
    public void ShaderRecordSupportsNestedStructsArraysBoolsAndSharedStruct()
    {
        const string code = """
            shader RtComplexRecord
            {
                struct Inner { bool Flag; float3 Tint; };
                struct SharedRec { Inner Nested; float Weights[2]; bool Enabled; };
                struct Payload { float4 Color; };

                StructuredBuffer<SharedRec> Records;
                [shaderrecord] SharedRec Local;

                [shader("closesthit")]
                void ClosestHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    float w = Local.Enabled ? Local.Weights[0] : Records[0].Weights[1];
                    p.Color = float4(Local.Nested.Flag ? Local.Nested.Tint : Records[0].Nested.Tint, w);
                }
            }
            """;

        Mix("RtComplexRecord", code);
    }

    [Fact]
    public void OverrideInheritsRayTracingStageAndDeduplicatesHitAttributes()
    {
        const string baseCode = """
            shader RtInheritBase
            {
                struct Payload { float4 Color; };
                struct CustomAttr { float2 Uv; };

                void HelperReport()
                {
                    CustomAttr attr = { float2(0.25, 0.75) };
                    ReportHit(1.0, 0, attr);
                }

                [shader("miss")]
                void Miss(inout Payload p) { p.Color = float4(0, 0, 0, 1); }

                [shader("intersection")]
                void Intersect() { HelperReport(); }
            }
            """;
        File.WriteAllText(Path.Combine(sourceDir.FullName, "RtInheritBase.sdsl"), baseCode);

        const string derivedCode = """
            shader RtInheritDerived : RtInheritBase
            {
                override void Miss(inout Payload p) { p.Color = float4(1, 1, 1, 1); }

                override void Intersect()
                {
                    HelperReport();
                    CustomAttr attr = { float2(0.5, 0.5) };
                    ReportHit(2.0, 1, attr);
                }
            }
            """;

        var (_, entryPoints, disassembly) = Mix("RtInheritDerived", derivedCode);
        Assert.Equal(2, entryPoints.Count);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(disassembly, @"OpVariable %\S+ HitAttributeKHR\b").Count);
    }

    [Fact]
    public void DerivativesInRayTracingStageAreRejected()
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "RtDeriv.sdsl"), """
            shader RtDeriv
            {
                struct Payload { float4 Color; };
                Texture2D Tex;
                SamplerState Linear;

                [shader("closesthit")]
                void ClosestHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    p.Color = Tex.Sample(Linear, a.barycentrics);
                }
            }
            """);

        var (ok, log, _, _, _) = MixCore("RtDeriv");
        Assert.False(ok);
        Assert.Contains("ClosestHit", log);
    }

    [Theory]
    [InlineData("[shader(\"unknown\")] void F() {}")]
    [InlineData("[shader(\"raygeneration\")] int F() { return 0; }")]
    [InlineData("[shader(\"raygeneration\")] void F(int x) {}")]
    [InlineData("[shader(\"miss\")] void F(Payload p) {}")]
    [InlineData("[shader(\"closesthit\")] void F(inout Payload p) {}")]
    [InlineData("[shader(\"closesthit\")] void F(inout Payload p, inout BuiltInTriangleIntersectionAttributes a) {}")]
    [InlineData("[shader(\"callable\")] void F(inout int x) {}")]
    [InlineData("[shader(\"raygeneration\")] [shader(\"intersection\")] void F() {}")]
    [InlineData("[shaderrecord] float BadRecord;")]
    [InlineData("[shaderrecord] static Payload BadStaticRecord;")]
    [InlineData("cbuffer BadCb { [shaderrecord] Payload InCb; }")]
    public void InvalidRayTracingStageOrRecordReportsSDSL0328(string member)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "InvalidRT.sdsl"), $$"""
            shader InvalidRT
            {
                struct Payload { float4 Color; };
                {{member}}
            }
            """);

        var (ok, log, _, _, _) = MixCore("InvalidRT");
        Assert.False(ok);
        Assert.Contains("SDSL0328", log);
    }

    [Fact]
    public void AnyHitOutPayloadHelperCopiesPayloadBeforeTerminating()
    {
        const string code = """
            shader RtAnyHitOutHelper
            {
                struct Payload { float4 Color; };

                void Reject(out Payload q)
                {
                    q.Color = float4(0, 1, 0, 1);
                    IgnoreHit();
                }

                [shader("anyhit")]
                void AnyHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    Reject(p);
                }
            }
            """;

        var (_, _, disassembly) = Mix("RtAnyHitOutHelper", code);
        var incoming = System.Text.RegularExpressions.Regex.Match(disassembly, @"(%\S+) = OpVariable %\S+ IncomingRayPayloadKHR").Groups[1].Value;
        var body = System.Text.RegularExpressions.Regex.Match(disassembly, @"%[^\s]*Reject[^\s]* = OpFunction .*?OpFunctionEnd", System.Text.RegularExpressions.RegexOptions.Singleline).Value;
        Assert.Contains($"OpStore {incoming} ", body);
    }

    [Fact]
    public void DuplicateRayTracingEntryPointNamesFailCleanly()
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "DupRtNames.sdsl"), """
            shader DupRtNames
            {
                struct PayloadA { float4 Color; };
                struct PayloadB { float Value; };

                [shader("miss")]
                void OnMiss(inout PayloadA p) { p.Color = 0; }

                [shader("miss")]
                void OnMiss(inout PayloadB p) { p.Value = 0; }
            }
            """);

        var (ok, log, _, _, _) = MixCore("DupRtNames");
        Assert.False(ok);
        Assert.Contains("Duplicate ray tracing entry point name 'OnMiss'", log);
    }

    private (EffectReflection Reflection, List<InterfaceProcessor.EntryPointInfo> EntryPoints, string Disassembly) Mix(string name, string code)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);
        var (ok, log, bytecode, reflection, entryPoints) = MixCore(name);
        Assert.True(ok, log);
        var validation = Spv.ValidateBinary(bytecode, targetVulkan: true);
        Assert.True(validation.IsValid, validation.Output);
        return (reflection!, entryPoints!, Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name));
    }

    private (bool Ok, string Log, byte[] Bytecode, EffectReflection? Reflection, List<InterfaceProcessor.EntryPointInfo>? EntryPoints) MixCore(string name)
    {
        var mixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName));
        var log = new LoggerResult();
        var options = new ShaderMixer.Options(ResourcesRegisterSeparate: false, StripGoogleUserType: true, Direct3DStructuredBufferLayout: true);
        try
        {
            var ok = mixer.MergeSDSL(new ShaderClassSource(name), options, log, out var bytecode, out var reflection, out _, out var entryPoints);
            return (ok && !log.HasErrors, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)), bytecode.ToArray(), reflection, entryPoints);
        }
        catch (InvalidOperationException e)
        {
            return (false, e.Message, [], null, null);
        }
    }
}
