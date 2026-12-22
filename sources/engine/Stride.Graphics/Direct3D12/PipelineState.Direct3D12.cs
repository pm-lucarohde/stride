// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Linq;

using Silk.NET.Core.Native;
using Silk.NET.DXGI;
using Silk.NET.Direct3D12;

using Stride.Core.UnsafeExtensions;
using Stride.Core.Mathematics;
using Stride.Shaders;

using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics
{
    // Type aliases to aid readability in this file
    using DescriptorRangesByShaderStageMap = Dictionary<ShaderStage, List<DescriptorRange1>>;


    public unsafe partial class PipelineState
    {
        private ID3D12PipelineState* compiledPipelineState;
        private ID3D12RootSignature* nativeRootSignature;

        /// <summary>
        ///   Gets the internal Direct3D 12 Pipeline State that was compiled from the provided
        ///   <see cref="PipelineStateDescription"/>.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        internal ComPtr<ID3D12PipelineState> CompiledState => ToComPtr(compiledPipelineState);

        /// <summary>
        ///   Gets the internal Direct3D 12 Root Signature.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        internal ComPtr<ID3D12RootSignature> RootSignature => ToComPtr(nativeRootSignature);

        /// <summary>
        ///   Gets the Direct3D 12 <see cref="D3DPrimitiveTopology"/> indicating how vertices in the rendered geometry
        ///   are to be interpreted to form primitives.
        /// </summary>
        internal D3DPrimitiveTopology PrimitiveTopology { get; }

        /// <summary>
        ///   Gets a value indicating whether to enables scissor testing.
        ///   Pixels outside the active scissor rectangles are culled.
        /// </summary>
        /// <remarks>
        ///   When enabled, only pixels inside the active scissor rectangles configured in the <see cref="CommandList"/> are rendered.
        ///   This is commonly used for UI rendering, partial redraws, or performance optimization.
        /// </remarks>
        internal bool HasScissorEnabled { get; }

        /// <summary>
        ///   Gets a value indicating whether the Pipeline State represents the state of the compute pipeline.
        /// </summary>
        /// <value>
        ///   <see langword="true"/> if the Pipeline State represents the state of the compute pipeline;
        ///   <see langword="false"/> if it represents the state of the graphics pipeline.
        /// </value>
        internal bool IsCompute { get; }

        // Counts of Root Parameters to bind for each Descriptor Set layout
        private readonly int[] srvBindCountPerLayout;
        private readonly int[] samplerBindCountPerLayout;

        /// <summary>Root parameter index for the bindless texture table (space 1), or -1 if unused.</summary>
        internal int BindlessTexturesRootParam { get; } = -1;

        /// <summary>Root parameter index for the bindless buffer table (space 2), or -1 if unused.</summary>
        internal int BindlessBuffersRootParam { get; } = -1;

        /// <summary>
        ///   A map of the number of Root Parameters to bind for each Descriptor Set layout
        ///   (corresponding to Graphics Resource groups (<c>rgroup</c>s) in Effects / Shaders) for
        ///   Descriptors of Shader Resource Views (SRVs).
        /// </summary>
        internal ReadOnlySpan<int> SrvBindCountPerLayout => srvBindCountPerLayout;
        /// <summary>
        ///   A map of the number of Root Parameters to bind for each Descriptor Set layout
        ///   (corresponding to Graphics Resource groups (<c>rgroup</c>s) in Effects / Shaders) for
        ///   Descriptors of Samplers.
        /// </summary>
        internal ReadOnlySpan<int> SamplerBindCountPerLayout => samplerBindCountPerLayout;


        /// <summary>
        ///   Initializes a new instance of the <see cref="PipelineState"/> class.
        /// </summary>
        /// <param name="graphicsDevice">The Graphics Device.</param>
        /// <param name="pipelineStateDescription">A description of the desired graphics pipeline configuration.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The reflected Effect bytecode in <paramref name="pipelineStateDescription"/> specifies a Shader stage that is invalid.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="pipelineStateDescription"/> specifies a <see cref="PrimitiveType"/> that is invalid.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   When configuring the Descriptors for the reflected Effect bytecode in <paramref name="pipelineStateDescription"/>,
        ///   an invalid <see cref="ShaderStage"/> was found.
        /// </exception>
        /// <exception cref="NotSupportedException">
        ///   Static Samplers can only have opaque black, opaque white or transparent black as border color.
        /// </exception>
        /// <exception cref="NotImplementedException">
        ///   The reflected Effect bytecode in <paramref name="pipelineStateDescription"/> specifies an <see cref="EffectParameterClass"/>
        ///   of an unsupported type. Only Shader Resource Views, Unordered Access Views, and Constant Buffer Views
        ///   are supported.
        /// </exception>
        internal PipelineState(GraphicsDevice graphicsDevice, PipelineStateDescription pipelineStateDescription) : base(graphicsDevice)
        {
            Debug.Assert(pipelineStateDescription is not null);
            if (pipelineStateDescription.RootSignature is null)
                return;

            var tempMemoryAllocations = new List<nint>();

            var effectReflection = pipelineStateDescription.EffectBytecode.Reflection;

            var computeShader = pipelineStateDescription.EffectBytecode.Stages.FirstOrDefault(e => e.Stage == ShaderStage.Compute);
            IsCompute = computeShader is not null;

            var rootSignature = BuildRootSignature(graphicsDevice, pipelineStateDescription.EffectBytecode, pipelineStateDescription.RootSignature,
                                                   allowInputAssembler: !IsCompute,
                                                   out srvBindCountPerLayout, out samplerBindCountPerLayout,
                                                   out var bindlessTexturesRootParam, out var bindlessBuffersRootParam);
            BindlessTexturesRootParam = bindlessTexturesRootParam;
            BindlessBuffersRootParam = bindlessBuffersRootParam;

            HResult result;

            // Check if it should use compute pipeline state
            if (IsCompute)
            {
                var nativePipelineStateDescription = new ComputePipelineStateDesc
                {
                    CS = GetShaderBytecode(computeShader.Data),
                    Flags =  PipelineStateFlags.None,
                    PRootSignature = rootSignature
                };

                result = NativeDevice.CreateComputePipelineState(in nativePipelineStateDescription, out ComPtr<ID3D12PipelineState> pipelineState);

                if (result.IsFailure)
                    result.Throw();

                compiledPipelineState = pipelineState;
            }
            else // Graphics Pipeline State
            {
                var nativePipelineStateDescription = new GraphicsPipelineStateDesc
                {
                    InputLayout = PrepareInputLayout(pipelineStateDescription.InputElements, effectReflection.InputAttributes),
                    PRootSignature = rootSignature,
                    RasterizerState = CreateRasterizerState(pipelineStateDescription.RasterizerState),
                    BlendState = CreateBlendState(pipelineStateDescription.BlendState),
                    SampleMask = pipelineStateDescription.SampleMask,
                    DSVFormat = (Format) pipelineStateDescription.Output.DepthStencilFormat,
                    DepthStencilState = CreateDepthStencilState(pipelineStateDescription.DepthStencilState),
                    NumRenderTargets = (uint) pipelineStateDescription.Output.RenderTargetCount,
                    // TODO: D3D12: Hardcoded Stream-Output in PipelineState
                    StreamOutput = new StreamOutputDesc(),
                    PrimitiveTopologyType = GetPrimitiveTopologyType(pipelineStateDescription.PrimitiveType),
                    // The sample count of the render targets (MultisampleCount.None = 1)
                    SampleDesc = new SampleDesc((uint)Math.Max((int)pipelineStateDescription.Output.MultisampleCount, 1), 0)
                };

                // Disable Depth Buffer if no format specified
                if (nativePipelineStateDescription.DSVFormat == Format.FormatUnknown)
                    nativePipelineStateDescription.DepthStencilState.DepthEnable = false;

                var rtvFormats = nativePipelineStateDescription.RTVFormats.AsSpan();
                Debug.Assert(sizeof(PixelFormat) == sizeof(Format));
                Debug.Assert(rtvFormats.Length == pipelineStateDescription.Output.RenderTargetFormats.Length);
                // Only the bound Render Targets: Direct3D 12 requires FormatUnknown (left as is) from NumRenderTargets on
                var renderTargetCount = pipelineStateDescription.Output.RenderTargetCount;
                pipelineStateDescription.Output.RenderTargetFormats[..renderTargetCount].As<PixelFormat, Format>().CopyTo(rtvFormats);

                foreach (var stage in pipelineStateDescription.EffectBytecode.Stages)
                {
                    var shaderBytecode = GetShaderBytecode(stage.Data);

                    switch (stage.Stage)
                    {
                        case ShaderStage.Vertex:   nativePipelineStateDescription.VS = shaderBytecode; break;
                        case ShaderStage.Hull:     nativePipelineStateDescription.HS = shaderBytecode; break;
                        case ShaderStage.Domain:   nativePipelineStateDescription.DS = shaderBytecode; break;
                        case ShaderStage.Geometry: nativePipelineStateDescription.GS = shaderBytecode; break;
                        case ShaderStage.Pixel:    nativePipelineStateDescription.PS = shaderBytecode; break;

                        default:
                            throw new ArgumentOutOfRangeException(nameof(pipelineStateDescription), "Invalid Shader stage specified in the Effect bytecode.");
                    }
                }

                result = NativeDevice.CreateGraphicsPipelineState(in nativePipelineStateDescription, out ComPtr<ID3D12PipelineState> pipelineState);

                if (result.IsFailure)
                    result.Throw();

                compiledPipelineState = pipelineState;
            }

            nativeRootSignature = rootSignature;
            PrimitiveTopology = (D3DPrimitiveTopology) pipelineStateDescription.PrimitiveType;
            HasScissorEnabled = pipelineStateDescription.RasterizerState.ScissorTestEnable;

            FreeAllTempMemoryAllocations();

            //
            // Returns a Direct3D 12 Shader Bytecode for the corresponding Shader bytecode bytes.
            //
            Silk.NET.Direct3D12.ShaderBytecode GetShaderBytecode(byte[] bytes)
            {
                var bytecodeBuffer = AllocateTempMemory(bytes.Length);

                var destSpan = new Span<byte>((void*) bytecodeBuffer, bytes.Length);
                bytes.AsSpan().CopyTo(destSpan);

                return new Silk.NET.Direct3D12.ShaderBytecode
                {
                    BytecodeLength = (nuint) bytes.Length,
                    PShaderBytecode = (void*) bytecodeBuffer
                };
            }

            //
            // Gets the corresponding Direct3D 12 primitive topology type from a Stride PrimitiveType.
            //
            static PrimitiveTopologyType GetPrimitiveTopologyType(PrimitiveType primitiveType)
            {
                return primitiveType switch
                {
                    PrimitiveType.Undefined => PrimitiveTopologyType.Undefined,

                    PrimitiveType.PointList => PrimitiveTopologyType.Point,

                    PrimitiveType.LineList or
                    PrimitiveType.LineStrip or
                    PrimitiveType.LineListWithAdjacency or
                    PrimitiveType.LineStripWithAdjacency => PrimitiveTopologyType.Line,

                    PrimitiveType.TriangleList or
                    PrimitiveType.TriangleStrip or
                    PrimitiveType.TriangleListWithAdjacency or
                    PrimitiveType.TriangleStripWithAdjacency => PrimitiveTopologyType.Triangle,

                    >= PrimitiveType.PatchList and < PrimitiveType.PatchList + 32 => PrimitiveTopologyType.Patch,

                    _ => throw new ArgumentOutOfRangeException(nameof(primitiveType), "Invalid PrimitiveType in PipelineStateDescription.")
                };
            }

            //
            // Prepares the input layout description from the input elements.
            //
            InputLayoutDesc PrepareInputLayout(InputElementDescription[] inputElements, List<ShaderInputAttributeDescription> inputAttributes)
            {
                if (inputElements is null || inputElements.Length == 0)
                {
                    return default;
                }

                var inputElementsBufferSize = inputElements.Length * sizeof(InputElementDesc);
                var inputElementsBuffer = AllocateTempMemory(inputElementsBufferSize);

                var dstInputElements = (InputElementDesc*) inputElementsBuffer;

                var pTexCoordSemantic = SilkMarshal.StringToPtr("TEXCOORD");

                var dstInputElementsCount = 0;
                for (int i = 0; i < inputElements.Length; ++i)
                {
                    ref var srcInputElement = ref pipelineStateDescription.InputElements[i];

                    tempMemoryAllocations.Add(pTexCoordSemantic);

                    // Find matching element in input attributes
                    // Note: in our shader generated by spirv_to_dxil, semantic info is gone
                    // and locations will be renamed TEXCOORDX with X being the inputAttribute.Location
                    foreach (var inputAttribute in inputAttributes)
                    {
                        if (inputAttribute.SemanticName == srcInputElement.SemanticName && inputAttribute.SemanticIndex == srcInputElement.SemanticIndex)
                        {
                            dstInputElements[dstInputElementsCount++] = new InputElementDesc
                            {
                                Format = (Format)srcInputElement.Format,
                                AlignedByteOffset = (uint)srcInputElement.AlignedByteOffset,
                                SemanticName = (byte*)pTexCoordSemantic,
                                SemanticIndex = (uint)inputAttribute.Location,
                                InputSlot = (uint)srcInputElement.InputSlot,
                                InputSlotClass = (Silk.NET.Direct3D12.InputClassification)srcInputElement.InputSlotClass,
                                InstanceDataStepRate = (uint)srcInputElement.InstanceDataStepRate
                            };
                            break;
                        }
                    }
                }

                return new InputLayoutDesc
                {
                    NumElements = (uint)dstInputElementsCount,
                    PInputElementDescs = dstInputElements
                };
            }

            //
            // Creates a Direct3D 12 Blend State description from the provided description.
            //
            BlendDesc CreateBlendState(BlendStateDescription description)
            {
                var nativeDescription = new BlendDesc
                {
                    AlphaToCoverageEnable = description.AlphaToCoverageEnable,
                    IndependentBlendEnable = description.IndependentBlendEnable
                };

                var renderTargets = description.RenderTargets;
                for (int i = 0; i < 8; ++i)
                {
                    ref var renderTarget = ref renderTargets[i];
                    ref var nativeRenderTarget = ref nativeDescription.RenderTarget[i];

                    nativeRenderTarget.BlendEnable = renderTarget.BlendEnable;
                    nativeRenderTarget.SrcBlend = (Silk.NET.Direct3D12.Blend)renderTarget.ColorSourceBlend;
                    nativeRenderTarget.DestBlend = (Silk.NET.Direct3D12.Blend)renderTarget.ColorDestinationBlend;
                    nativeRenderTarget.BlendOp = (BlendOp)renderTarget.ColorBlendFunction;
                    nativeRenderTarget.SrcBlendAlpha = (Silk.NET.Direct3D12.Blend)renderTarget.AlphaSourceBlend;
                    nativeRenderTarget.DestBlendAlpha = (Silk.NET.Direct3D12.Blend)renderTarget.AlphaDestinationBlend;
                    nativeRenderTarget.BlendOpAlpha = (BlendOp)renderTarget.AlphaBlendFunction;
                    nativeRenderTarget.RenderTargetWriteMask = (byte)renderTarget.ColorWriteChannels;
                }

                return nativeDescription;
            }

            //
            // Creates a Direct3D 12 Rasterizer State description from the provided description.
            //
            RasterizerDesc CreateRasterizerState(RasterizerStateDescription description)
            {
                RasterizerDesc nativeDescription = new()
                {
                    CullMode = (Silk.NET.Direct3D12.CullMode) description.CullMode,
                    FillMode = (Silk.NET.Direct3D12.FillMode) description.FillMode,
                    FrontCounterClockwise = description.FrontFaceCounterClockwise,
                    DepthBias = description.DepthBias,
                    SlopeScaledDepthBias = description.SlopeScaleDepthBias,
                    DepthBiasClamp = description.DepthBiasClamp,
                    DepthClipEnable = description.DepthClipEnable,
                    MultisampleEnable = description.MultisampleCount >= MultisampleCount.None,
                    AntialiasedLineEnable = description.MultisampleAntiAliasLine,

                    ConservativeRaster = ConservativeRasterizationMode.Off,
                    ForcedSampleCount = 0
                };

                return nativeDescription;
            }

            //
            // Creates a Direct3D 12 Depth-Stencil State from the provided description.
            //
            DepthStencilDesc CreateDepthStencilState(DepthStencilStateDescription description)
            {
                DepthStencilDesc nativeDescription = new()
                {
                    DepthEnable = description.DepthBufferEnable,
                    DepthFunc = (ComparisonFunc) description.DepthBufferFunction,
                    DepthWriteMask = description.DepthBufferWriteEnable ? DepthWriteMask.All : DepthWriteMask.Zero,

                    StencilEnable = description.StencilEnable,
                    StencilReadMask = description.StencilMask,
                    StencilWriteMask = description.StencilWriteMask,

                    FrontFace =
                {
                    StencilFailOp = (StencilOp) description.FrontFace.StencilFail,
                    StencilPassOp = (StencilOp) description.FrontFace.StencilPass,
                    StencilDepthFailOp = (StencilOp) description.FrontFace.StencilDepthBufferFail,
                    StencilFunc = (ComparisonFunc) description.FrontFace.StencilFunction
                },
                    BackFace =
                {
                    StencilFailOp = (StencilOp) description.BackFace.StencilFail,
                    StencilPassOp = (StencilOp) description.BackFace.StencilPass,
                    StencilDepthFailOp = (StencilOp) description.BackFace.StencilDepthBufferFail,
                    StencilFunc = (ComparisonFunc) description.BackFace.StencilFunction
                }
                };

                return nativeDescription;
            }

            //
            // Allocates a temporary block of memory of the specified size that must be freed by the
            // end of the <see cref="PipelineState"/> constructor calling <see cref="FreeAllTempMemoryAllocations()"/>.
            //
            nint AllocateTempMemory(int byteCount)
            {
                var allocatedBuffer = SilkMarshal.Allocate(byteCount);
                tempMemoryAllocations.Add(allocatedBuffer);

                return allocatedBuffer;
            }

            //
            // Frees all the temporary memory blocks allocated during the creation and configuration of the
            // pipeline state object.
            //
            void FreeAllTempMemoryAllocations()
            {
                foreach (var bufferPtr in tempMemoryAllocations)
                    SilkMarshal.Free(bufferPtr);

                tempMemoryAllocations.Clear();
            }
        }

        /// <summary>Gets whether a stage of <paramref name="effectBytecode"/> binds a resource in a register space of the bindless tables.</summary>
        /// <remarks>DXR libraries carry no validation part to read: they are taken as reading the tables.</remarks>
        internal static bool DxilUsesBindlessDescriptorSets(EffectBytecode effectBytecode)
        {
            foreach (var stage in effectBytecode.Stages)
            {
                var isLibrary = stage.Stage is ShaderStage.RayGeneration or ShaderStage.Miss or ShaderStage.ClosestHit
                    or ShaderStage.AnyHit or ShaderStage.Intersection or ShaderStage.Callable;
                if (DxilUsesBindlessSpaces(stage.Data) ?? isLibrary)
                    return true;
            }
            return false;
        }

        // Reads the resource bindings of the pipeline state validation part (PSV0) of a DXIL container; null without that part
        private static bool? DxilUsesBindlessSpaces(ReadOnlySpan<byte> container)
        {
            const uint ContainerFourCC = 0x43425844, ValidationFourCC = 0x30565350; // "DXBC", "PSV0"
            if (container.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(container) != ContainerFourCC)
                return null;
            var partCount = BinaryPrimitives.ReadUInt32LittleEndian(container[28..]);
            for (var i = 0; i < partCount && 32 + 4 * (i + 1) <= container.Length; i++)
            {
                var partOffsetU = BinaryPrimitives.ReadUInt32LittleEndian(container[(32 + 4 * i)..]);
                if (partOffsetU > (uint)container.Length || container.Length - (int)partOffsetU < 8)
                    continue;
                var partOffset = (int)partOffsetU;
                if (BinaryPrimitives.ReadUInt32LittleEndian(container[partOffset..]) != ValidationFourCC)
                    continue;
                var partSize = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(container[(partOffset + 4)..]), (uint)(container.Length - partOffset - 8));
                var part = container.Slice(partOffset + 8, partSize);
                if (part.Length < 4)
                    return null;
                // Runtime info of its own size, then the resource count and size of each bind entry (type, space, lower, upper, ...)
                var runtimeInfoSize = BinaryPrimitives.ReadUInt32LittleEndian(part);
                if (runtimeInfoSize > (uint)part.Length - 4 || part.Length - 4 - (int)runtimeInfoSize < 4)
                    return null;
                var offset = 4 + (int)runtimeInfoSize;
                var resourceCount = BinaryPrimitives.ReadUInt32LittleEndian(part[offset..]);
                if (resourceCount == 0)
                    return false;
                if (part.Length - offset < 8)
                    return null;
                var entrySize = BinaryPrimitives.ReadUInt32LittleEndian(part[(offset + 4)..]);
                if (entrySize < 8)
                    return null;
                for (uint r = 0; r < resourceCount; r++)
                {
                    var entryOffset = (long)offset + 8 + (long)r * entrySize;
                    if (entryOffset + 8 > part.Length)
                        return null;
                    var space = BinaryPrimitives.ReadUInt32LittleEndian(part[((int)entryOffset + 4)..]);
                    if (BindlessResources.IsBindlessSpace(space))
                        return true;
                }
                return false;
            }
            return null;
        }

        /// <summary>Builds a Root Signature 1.1 for graphics, compute or ray tracing pipelines, adding volatile bindless tables when needed.</summary>
        internal static ComPtr<ID3D12RootSignature> BuildRootSignature(
            GraphicsDevice graphicsDevice, EffectBytecode effectBytecode, RootSignature rootSignature, bool allowInputAssembler,
            out int[] srvBindCountPerLayout, out int[] samplerBindCountPerLayout,
            out int bindlessTexturesRootParam, out int bindlessBuffersRootParam)
        {
            var effectReflection = effectBytecode.Reflection;
            var tempAllocations = new List<nint>();
            try
            {
                nint Alloc(int byteCount)
                {
                    var mem = Marshal.AllocHGlobal(byteCount);
                    tempAllocations.Add(mem);
                    return mem;
                }

                var layouts = rootSignature.EffectDescriptorSetReflection.Layouts;
                var rootParams = new List<RootParameter1>();
                var staticSamplers = new List<StaticSamplerDesc>();
                srvBindCountPerLayout = new int[layouts.Count];
                samplerBindCountPerLayout = new int[layouts.Count];

                for (int layoutIndex = 0; layoutIndex < layouts.Count; layoutIndex++)
                {
                    var layout = layouts[layoutIndex];
                    if (layout.Layout is null)
                        continue;

                    var srvRanges = new DescriptorRangesByShaderStageMap();
                    var samplerRanges = new DescriptorRangesByShaderStageMap();
                    int srvOffset = 0, samplerOffset = 0;

                    foreach (var entry in layout.Layout.Entries)
                    {
                        var isSampler = entry.Class == EffectParameterClass.Sampler;
                        foreach (var binding in effectReflection.ResourceBindings)
                        {
                            if (binding.KeyInfo.Key != entry.Key)
                                continue;

                            var map = isSampler ? samplerRanges : srvRanges;
                            if (!map.TryGetValue(binding.Stage, out var list))
                                list = map[binding.Stage] = [];

                            if (isSampler)
                            {
                                if (entry.ImmutableSampler is not null)
                                {
                                    staticSamplers.Add(new StaticSamplerDesc
                                    {
                                        ShaderVisibility = ShaderVisibility.All,
                                        ShaderRegister = (uint)binding.SlotStart,
                                        RegisterSpace = 0,
                                        Filter = (Filter)entry.ImmutableSampler.Description.Filter,
                                        ComparisonFunc = (ComparisonFunc)entry.ImmutableSampler.Description.CompareFunction,
                                        BorderColor = ConvertToStaticBorderColorStatic(entry.ImmutableSampler.Description.BorderColor),
                                        AddressU = (Silk.NET.Direct3D12.TextureAddressMode)entry.ImmutableSampler.Description.AddressU,
                                        AddressV = (Silk.NET.Direct3D12.TextureAddressMode)entry.ImmutableSampler.Description.AddressV,
                                        AddressW = (Silk.NET.Direct3D12.TextureAddressMode)entry.ImmutableSampler.Description.AddressW,
                                        MinLOD = entry.ImmutableSampler.Description.MinMipLevel,
                                        MaxLOD = entry.ImmutableSampler.Description.MaxMipLevel,
                                        MipLODBias = entry.ImmutableSampler.Description.MipMapLevelOfDetailBias,
                                        MaxAnisotropy = (uint)entry.ImmutableSampler.Description.MaxAnisotropy,
                                    });
                                }
                                else
                                {
                                    list.Add(new DescriptorRange1
                                    {
                                        RangeType = DescriptorRangeType.Sampler,
                                        NumDescriptors = (uint)entry.ArraySize,
                                        BaseShaderRegister = (uint)binding.SlotStart,
                                        RegisterSpace = 0,
                                        Flags = DescriptorRangeFlags.DescriptorsVolatile,
                                        OffsetInDescriptorsFromTableStart = (uint)samplerOffset,
                                    });
                                }
                            }
                            else
                            {
                                var rangeType = binding.Class switch
                                {
                                    EffectParameterClass.ConstantBuffer => DescriptorRangeType.Cbv,
                                    EffectParameterClass.ShaderResourceView => DescriptorRangeType.Srv,
                                    EffectParameterClass.UnorderedAccessView => DescriptorRangeType.Uav,
                                    _ => throw new NotImplementedException("Only SRVs, UAVs, and CBVs are supported."),
                                };
                                list.Add(new DescriptorRange1
                                {
                                    RangeType = rangeType,
                                    NumDescriptors = (uint)entry.ArraySize,
                                    BaseShaderRegister = (uint)binding.SlotStart,
                                    RegisterSpace = 0,
                                    Flags = DescriptorRangeFlags.DescriptorsVolatile | DescriptorRangeFlags.DataVolatile,
                                    OffsetInDescriptorsFromTableStart = (uint)srvOffset,
                                });
                            }
                        }

                        if (isSampler)
                        {
                            if (entry.ImmutableSampler is null)
                                samplerOffset += entry.ArraySize;
                        }
                        else
                        {
                            srvOffset += entry.ArraySize;
                        }
                    }

                    void EmitTables(DescriptorRangesByShaderStageMap map, ref int bindCount)
                    {
                        foreach (var (_, ranges) in map)
                        {
                            if (ranges.Count <= 0)
                                continue;
                            var byteSize = ranges.Count * sizeof(DescriptorRange1);
                            var ptr = Alloc(byteSize);
                            CollectionsMarshal.AsSpan(ranges).Cast<DescriptorRange1, byte>().CopyTo(new Span<byte>((void*)ptr, byteSize));
                            rootParams.Add(new RootParameter1
                            {
                                ShaderVisibility = ShaderVisibility.All,
                                ParameterType = RootParameterType.TypeDescriptorTable,
                                DescriptorTable = new RootDescriptorTable1
                                {
                                    NumDescriptorRanges = (uint)ranges.Count,
                                    PDescriptorRanges = (DescriptorRange1*)ptr,
                                },
                            });
                            bindCount++;
                        }
                    }

                    EmitTables(srvRanges, ref srvBindCountPerLayout[layoutIndex]);
                    EmitTables(samplerRanges, ref samplerBindCountPerLayout[layoutIndex]);
                }

                bindlessTexturesRootParam = -1;
                bindlessBuffersRootParam = -1;
                if (DxilUsesBindlessDescriptorSets(effectBytecode))
                {
                    if (graphicsDevice.Features.BindlessTier == BindlessTier.None)
                        throw new NotSupportedException("This effect reads bindless resource tables, which are not supported on this device.");

                    bindlessTexturesRootParam = AddUnboundedBindlessTable(BindlessResources.TextureRegisterSpace);
                    bindlessBuffersRootParam = AddUnboundedBindlessTable(BindlessResources.BufferRegisterSpace);

                    int AddUnboundedBindlessTable(uint registerSpace)
                    {
                        var ptr = (DescriptorRange1*)Alloc((int)BindlessResources.MaxTypesPerTable * sizeof(DescriptorRange1));
                        for (uint type = 0; type < BindlessResources.MaxTypesPerTable; type++)
                        {
                            ptr[type] = new DescriptorRange1
                            {
                                RangeType = DescriptorRangeType.Srv,
                                NumDescriptors = uint.MaxValue,
                                BaseShaderRegister = 0,
                                RegisterSpace = registerSpace + type * BindlessResources.RegisterSpaceStride,
                                Flags = DescriptorRangeFlags.DescriptorsVolatile | DescriptorRangeFlags.DataVolatile,
                                OffsetInDescriptorsFromTableStart = 0,
                            };
                        }
                        var index = rootParams.Count;
                        rootParams.Add(new RootParameter1
                        {
                            ShaderVisibility = ShaderVisibility.All,
                            ParameterType = RootParameterType.TypeDescriptorTable,
                            DescriptorTable = new RootDescriptorTable1
                            {
                                NumDescriptorRanges = BindlessResources.MaxTypesPerTable,
                                PDescriptorRanges = ptr,
                            },
                        });
                        return index;
                    }
                }

                var paramsBytes = rootParams.Count * sizeof(RootParameter1);
                var paramsPtr = paramsBytes > 0 ? Alloc(paramsBytes) : 0;
                if (paramsBytes > 0)
                    CollectionsMarshal.AsSpan(rootParams).Cast<RootParameter1, byte>().CopyTo(new Span<byte>((void*)paramsPtr, paramsBytes));

                var samplersBytes = staticSamplers.Count * sizeof(StaticSamplerDesc);
                var samplersPtr = samplersBytes > 0 ? Alloc(samplersBytes) : 0;
                if (samplersBytes > 0)
                    CollectionsMarshal.AsSpan(staticSamplers).Cast<StaticSamplerDesc, byte>().CopyTo(new Span<byte>((void*)samplersPtr, samplersBytes));

                var desc1 = new RootSignatureDesc1
                {
                    Flags = allowInputAssembler ? RootSignatureFlags.AllowInputAssemblerInputLayout : RootSignatureFlags.None,
                    NumParameters = (uint)rootParams.Count,
                    PParameters = (RootParameter1*)paramsPtr,
                    NumStaticSamplers = (uint)staticSamplers.Count,
                    PStaticSamplers = (StaticSamplerDesc*)samplersPtr,
                };
                var versionedDesc = new VersionedRootSignatureDesc(D3DRootSignatureVersion.Version11, desc11: desc1);

                using ComPtr<ID3D10Blob> rootSignatureBytes = default;
                using ComPtr<ID3D10Blob> errorMessagesBlob = default;
                HResult result = graphicsDevice.NativeDevice.QueryInterface(out ComPtr<ID3D12DeviceConfiguration> deviceConfiguration);
                if (result.IsSuccess)
                {
                    result = deviceConfiguration.SerializeVersionedRootSignature(in versionedDesc, ref rootSignatureBytes.GetPinnableReference(),
                                                                                 ref errorMessagesBlob.GetPinnableReference());
                    deviceConfiguration.Dispose();
                }
                else
                {
                    result = D3D12.GetApi().SerializeVersionedRootSignature(in versionedDesc, ref rootSignatureBytes.GetPinnableReference(),
                                                                            ref errorMessagesBlob.GetPinnableReference());
                }
                if (result.IsFailure)
                    result.Throw();

                result = graphicsDevice.NativeDevice.CreateRootSignature(nodeMask: 0, rootSignatureBytes.GetBufferPointer(), rootSignatureBytes.GetBufferSize(),
                                                                         out ComPtr<ID3D12RootSignature> nativeRootSig);
                if (result.IsFailure)
                    result.Throw();

                return nativeRootSig;
            }
            finally
            {
                foreach (var ptr in tempAllocations)
                    Marshal.FreeHGlobal(ptr);
            }
        }

        private static StaticBorderColor ConvertToStaticBorderColorStatic(Color4 color)
        {
            if (color == Color4.Black)
                return StaticBorderColor.OpaqueBlack;
            if (color == Color4.White)
                return StaticBorderColor.OpaqueWhite;
            if (color == Color4.TransparentBlack)
                return StaticBorderColor.TransparentBlack;
            throw new NotSupportedException("Static Samplers can only have opaque black, opaque white or transparent black as border color.");
        }

        /// <inheritdoc/>
        protected internal override void OnDestroyed(bool immediately = false)
        {
            if (immediately)
            {
                SafeRelease(ref nativeRootSignature);
                SafeRelease(ref compiledPipelineState);
            }
            else
            {
                // Command lists in flight may still reference them: released once the GPU is done, like the other resources
                if (nativeRootSignature is not null)
                    GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.FrameFence.NextFenceValue, ToComPtr(nativeRootSignature));
                if (compiledPipelineState is not null)
                    GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.FrameFence.NextFenceValue, ToComPtr(compiledPipelineState));
                nativeRootSignature = null;
                compiledPipelineState = null;
            }

            base.OnDestroyed(immediately);
        }
    }
}

#endif
