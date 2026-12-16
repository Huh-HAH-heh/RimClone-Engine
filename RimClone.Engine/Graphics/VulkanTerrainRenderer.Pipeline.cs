using Brutal;
using Brutal.Memory;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private VkPipelineLayout CreateTerrainPipelineLayout()
    {
        Span<VkPushConstantRange> ranges =
        [
            new VkPushConstantRange
            {
                StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                Offset = (ByteSize32)0,
                Size = (ByteSize32)(sizeof(float) * 24)
            }
        ];

        return _device.CreatePipelineLayout([], ranges, null);
    }

    private VkPipeline CreateTerrainPipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule CompileShader(ReadOnlySpan<byte> source, ShaderKind kind)
        {
            using var spirv = compiler.Compile(
                source, kind, "terrain"u8, "main"u8, options);

            return ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
                null);
        }

        using var shaderStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec3 inPosition;
                        layout(location = 1) in vec3 inNormal;
                        layout(location = 2) in vec3 inColor;
                        layout(location = 0) out vec3 baseColor;
                        layout(location = 1) out vec3 worldPosition;
                        layout(location = 2) out vec3 surfaceNormal;

                        layout(push_constant) uniform ScenePush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 16) vec4 cameraTarget;
                            layout(offset = 32) vec4 terrainColor;
                            layout(offset = 48) vec4 detailBounds;
                            layout(offset = 64) vec4 detailYBounds;
                        } scene;

                        void main()
                        {
                            worldPosition = inPosition;
                            vec3 relativePosition = inPosition - scene.cameraTarget.xyz;

                            float cy = cos(scene.yaw);
                            float sy = sin(scene.yaw);
                            vec3 yawPosition = vec3(
                                relativePosition.x * cy + relativePosition.z * sy,
                                relativePosition.y,
                                -relativePosition.x * sy + relativePosition.z * cy
                            );

                            float cp = cos(scene.pitch);
                            float sp = sin(scene.pitch);
                            float viewY = yawPosition.y * cp - yawPosition.z * sp;
                            float viewZ = yawPosition.y * sp + yawPosition.z * cp;

                            float depth = max(scene.cameraDistance - viewZ, 0.1);
                            float focal = 2.25;
                            float nearPlane = 0.1;
                            float farPlane = 12000.0;

                            gl_Position = vec4(
                                yawPosition.x * focal / scene.aspectRatio,
                                -viewY * focal,
                                ((depth - nearPlane) / (farPlane - nearPlane)) * depth,
                                depth
                            );

                            vec3 yawNormal = vec3(
                                inNormal.x * cy + inNormal.z * sy,
                                inNormal.y,
                                -inNormal.x * sy + inNormal.z * cy
                            );
                            vec3 rotatedNormal = vec3(
                                yawNormal.x,
                                yawNormal.y * cp - yawNormal.z * sp,
                                yawNormal.y * sp + yawNormal.z * cp
                            );

                            surfaceNormal = normalize(rotatedNormal);
                            baseColor = scene.terrainColor.rgb * inColor.rgb;
                        }
                        """u8,
                        ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec3 baseColor;
                        layout(location = 1) in vec3 worldPosition;
                        layout(location = 2) in vec3 surfaceNormal;
                        layout(location = 0) out vec4 outColor;

                        layout(push_constant) uniform ScenePush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 16) vec4 cameraTarget;
                            layout(offset = 32) vec4 terrainColor;
                            layout(offset = 48) vec4 detailBounds;
                            layout(offset = 64) vec4 detailYBounds;
                            layout(offset = 80) vec4 brushPreview;
                        } scene;

                        void main()
                        {
                            // terrainColor.w is a bit field: bit 0 enables the
                            // horizontal section discards fragments above its Y plane; bit 1 replaces
                            // geometry inside the active detailed tile volume; bit 4 enables the brush preview.
                            int renderFlags = int(scene.terrainColor.w + 0.5);
                            if ((renderFlags & 1) != 0 &&
                                worldPosition.y > scene.cameraTarget.w)
                                discard;

                            if ((renderFlags & 2) != 0 &&
                                worldPosition.x >= scene.detailBounds.x &&
                                worldPosition.x <= scene.detailBounds.z &&
                                worldPosition.z >= scene.detailBounds.y &&
                                worldPosition.z <= scene.detailBounds.w &&
                                worldPosition.y >= scene.detailYBounds.x &&
                                worldPosition.y <= scene.detailYBounds.y)
                                discard;

                            // gl_FrontFacing is the authoritative Vulkan rasterizer
                            // classification. Keep CullNone: back faces stay visible,
                            // but their lighting normal is flipped toward the viewer.
                            bool frontFace = gl_FrontFacing;
                            vec3 facingNormal = normalize(surfaceNormal);
                            if (!frontFace)
                                facingNormal = -facingNormal;

                            vec3 lightDirection = normalize(vec3(-0.45, 0.82, 0.35));
                            float diffuse = max(dot(facingNormal, lightDirection), 0.0);
                            vec3 shadedColor = baseColor * (0.70 + diffuse * 0.58);
                            if (!frontFace)
                                shadedColor *= vec3(0.82, 0.88, 0.96);

                            float brushRadius = scene.brushPreview.w;
                            if ((renderFlags & 16) != 0 && brushRadius > 0.0)
                            {
                                vec3 brushDelta = worldPosition - scene.brushPreview.xyz;
                                vec3 brushAbs = abs(brushDelta);

                                // Cheap AABB reject avoids distance work on almost
                                // every terrain fragment outside the small brush.
                                if (all(lessThanEqual(brushAbs, vec3(brushRadius))))
                                {
                                    float distanceSquared = dot(brushDelta, brushDelta);
                                    float radiusSquared = brushRadius * brushRadius;
                                    float edgeWidth = clamp(brushRadius * 0.08, 0.035, 0.18);
                                    float edgeBand = max(2.0 * brushRadius * edgeWidth, 0.001);

                                    float inside = 1.0 - smoothstep(
                                        radiusSquared - edgeBand,
                                        radiusSquared + 2.0 * brushRadius * 0.015,
                                        distanceSquared);
                                    float boundary = 1.0 - smoothstep(
                                        edgeBand * 0.25,
                                        edgeBand,
                                        abs(distanceSquared - radiusSquared));

                                    shadedColor = mix(
                                        shadedColor,
                                        vec3(0.10, 1.0, 0.22),
                                        inside * 0.78);
                                    shadedColor = mix(
                                        shadedColor,
                                        vec3(0.92, 1.0, 0.96),
                                        boundary * 0.96);
                                }
                            }

                            outColor = vec4(shadedColor, 1.0);
                        }
                        """u8,
                        ShaderKind.FragmentShader))
            ],
            null);

        var vertexInput = new VertexInput(1, 3)
            .AddBindingWithAttributes<TerrainGpuVertex>(0, 0, VkVertexInputRate.Vertex);

        var viewport = new VkViewport
        {
            Width = _extent.Width,
            Height = _extent.Height,
            MinDepth = 0.0f,
            MaxDepth = 1.0f
        };

        var scissor = new VkRect2D(_extent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor
        };

        VkPipelineDepthStencilStateCreateInfo depthStencilState = new()
        {
            DepthTestEnable = true,
            DepthWriteEnable = true,
            DepthCompareOp = VkCompareOp.LessOrEqual,
            DepthBoundsTestEnable = false,
            StencilTestEnable = false
        };

        VkPipelineColorBlendAttachmentState blendAttachment = new()
        {
            BlendEnable = false,
            SrcColorBlendFactor = VkBlendFactor.SrcAlpha,
            DstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask =
                VkColorComponentFlags.RBit |
                VkColorComponentFlags.GBit |
                VkColorComponentFlags.BBit |
                VkColorComponentFlags.ABit
        };
        VkPipelineColorBlendStateCreateInfo colorBlendState = new()
        {
            AttachmentCount = 1,
            Attachments = &blendAttachment
        };

        using var terrainRasterization = new PtrOwner<VkPipelineRasterizationStateCreateInfo>(
            new VkPipelineRasterizationStateCreateInfo
            {
                CullMode = VkCullModeFlags.None,
                LineWidth = 1.0f,
                FrontFace = VkFrontFace.Clockwise
            });

        return _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            new VkGraphicsPipelineCreateInfo
            {
                StageCount = shaderStages.Count,
                Stages = shaderStages,
                VertexInputState = vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                ViewportState = &viewportState,
                RasterizationState = terrainRasterization,
                MultisampleState = Presets.Multisample.None,
                DepthStencilState = &depthStencilState,
                ColorBlendState = &colorBlendState,
                Layout = _terrainPipelineLayout,
                RenderPass = _renderPass,
                Subpass = 0
            },
            null);
    }

    private VkPipeline CreateTerrainWirePipeline(bool depthTest)
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule CompileShader(ReadOnlySpan<byte> source, ShaderKind kind)
        {
            using var spirv = compiler.Compile(
                source, kind, "terrain-wire"u8, "main"u8, options);

            return ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
                null);
        }

        using var shaderStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec3 inPosition;
                        layout(location = 0) out vec3 worldPosition;

                        layout(push_constant) uniform ScenePush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 16) vec4 cameraTarget;
                            layout(offset = 32) vec4 terrainColor;
                            layout(offset = 48) vec4 detailBounds;
                            layout(offset = 64) vec4 detailYBounds;
                        } scene;

                        void main()
                        {
                            worldPosition = inPosition;
                            vec3 relativePosition = inPosition - scene.cameraTarget.xyz;

                            float cy = cos(scene.yaw);
                            float sy = sin(scene.yaw);
                            vec3 yawPosition = vec3(
                                relativePosition.x * cy + relativePosition.z * sy,
                                relativePosition.y,
                                -relativePosition.x * sy + relativePosition.z * cy
                            );

                            float cp = cos(scene.pitch);
                            float sp = sin(scene.pitch);
                            float viewY = yawPosition.y * cp - yawPosition.z * sp;
                            float viewZ = yawPosition.y * sp + yawPosition.z * cp;

                            float depth = max(scene.cameraDistance - viewZ, 0.1);
                            float focal = 2.25;
                            float nearPlane = 0.1;
                            float farPlane = 12000.0;

                            gl_Position = vec4(
                                yawPosition.x * focal / scene.aspectRatio,
                                -viewY * focal,
                                ((depth - nearPlane) / (farPlane - nearPlane)) * depth,
                                depth
                            );
                        }
                        """u8,
                        ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec3 worldPosition;
                        layout(location = 0) out vec4 outColor;

                        layout(push_constant) uniform ScenePush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 16) vec4 cameraTarget;
                            layout(offset = 32) vec4 terrainColor;
                            layout(offset = 48) vec4 detailBounds;
                            layout(offset = 64) vec4 detailYBounds;
                        } scene;

                        void main()
                        {
                            int renderFlags = int(scene.terrainColor.w + 0.5);

                            if ((renderFlags & 1) != 0 &&
                                worldPosition.y > scene.cameraTarget.w)
                                discard;

                            if ((renderFlags & 2) != 0 &&
                                worldPosition.x >= scene.detailBounds.x &&
                                worldPosition.x <= scene.detailBounds.z &&
                                worldPosition.z >= scene.detailBounds.y &&
                                worldPosition.z <= scene.detailBounds.w &&
                                worldPosition.y >= scene.detailYBounds.x &&
                                worldPosition.y <= scene.detailYBounds.y)
                                discard;

                            bool visibleEdge = (renderFlags & 8) != 0;
                            vec3 edgeColor = visibleEdge
                                ? vec3(0.18, 0.95, 1.0)
                                : vec3(1.0, 0.24, 0.14);
                            outColor = vec4(edgeColor, 1.0);
                        }
                        """u8,
                        ShaderKind.FragmentShader))
            ],
            null);

        var vertexInput = new VertexInput(1, 3)
            .AddBindingWithAttributes<TerrainGpuVertex>(0, 0, VkVertexInputRate.Vertex);

        var viewport = new VkViewport
        {
            Width = _extent.Width,
            Height = _extent.Height,
            MinDepth = 0.0f,
            MaxDepth = 1.0f
        };

        var scissor = new VkRect2D(_extent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor
        };

        VkPipelineDepthStencilStateCreateInfo depthStencilState = new()
        {
            DepthTestEnable = depthTest,
            DepthWriteEnable = false,
            DepthCompareOp = VkCompareOp.LessOrEqual,
            DepthBoundsTestEnable = false,
            StencilTestEnable = false
        };

        VkPipelineColorBlendAttachmentState blendAttachment = new()
        {
            BlendEnable = false,
            ColorWriteMask =
                VkColorComponentFlags.RBit |
                VkColorComponentFlags.GBit |
                VkColorComponentFlags.BBit |
                VkColorComponentFlags.ABit
        };

        VkPipelineColorBlendStateCreateInfo colorBlendState = new()
        {
            AttachmentCount = 1,
            Attachments = &blendAttachment
        };

        return _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            new VkGraphicsPipelineCreateInfo
            {
                StageCount = shaderStages.Count,
                Stages = shaderStages,
                VertexInputState = vertexInput,
                InputAssemblyState = Presets.InputAssembly.LineList,
                ViewportState = &viewportState,
                RasterizationState = Presets.Rasterization.Fill.CullNone,
                MultisampleState = Presets.Multisample.None,
                DepthStencilState = &depthStencilState,
                ColorBlendState = &colorBlendState,
                Layout = _terrainPipelineLayout,
                RenderPass = _renderPass,
                Subpass = 0
            },
            null);
    }
}
