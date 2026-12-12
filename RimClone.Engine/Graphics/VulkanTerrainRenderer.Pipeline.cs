using Brutal;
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
                Size = (ByteSize32)(sizeof(float) * 16)
            }
        ];

        return _device.CreatePipelineLayout([], ranges, null);
    }

    private VkPipeline CreateTerrainPipeline(bool upperOverlay)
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
                        layout(location = 3) in float inSurfaceKind;
                        layout(location = 0) out vec3 color;
                        layout(location = 1) out vec3 worldPosition;
                        layout(location = 2) flat out float surfaceKind;

                        layout(push_constant) uniform ScenePush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 16) vec4 cameraTarget;
                            layout(offset = 32) vec4 terrainColor;
                            layout(offset = 48) vec4 cutColor;
                        } scene;

                        void main()
                        {
                            worldPosition = inPosition;
                            surfaceKind = inSurfaceKind;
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
                            float viewY = yawPosition.y * cp + yawPosition.z * sp;
                            float viewZ = -yawPosition.y * sp + yawPosition.z * cp;

                            float depth = max(scene.cameraDistance - viewZ, 0.1);
                            float focal = 2.25;
                            float nearPlane = 0.1;
                            float farPlane = 12000.0;

                            gl_Position = vec4(
                                yawPosition.x * focal / scene.aspectRatio,
                                viewY * focal,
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
                                yawNormal.y * cp + yawNormal.z * sp,
                                -yawNormal.y * sp + yawNormal.z * cp
                            );

                            vec3 lightDirection = normalize(vec3(-0.45, 0.82, 0.35));
                            float diffuse = max(dot(normalize(rotatedNormal), lightDirection), 0.0);
                            color = scene.terrainColor.rgb * inColor.rgb * (0.70 + diffuse * 0.58);
                        }
                        """u8,
                        ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec3 color;
                        layout(location = 1) in vec3 worldPosition;
                        layout(location = 2) flat in float surfaceKind;
                        layout(location = 0) out vec4 outColor;

                        layout(push_constant) uniform ScenePush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 16) vec4 cameraTarget;
                            layout(offset = 32) vec4 terrainColor;
                            layout(offset = 48) vec4 cutColor;
                        } scene;

                        void main()
                        {
                            // The upper world mesh is static. Move its visible
                            // lower boundary with the camera's section height.
                            if (surfaceKind > 1.5 && worldPosition.y < scene.cameraTarget.w)
                                discard;

                            vec3 finalColor = color;
                            if (surfaceKind > 0.5 && surfaceKind < 1.5)
                            {
                                float stripe = step(
                                    0.5,
                                    fract((worldPosition.x + worldPosition.z * 0.71 + worldPosition.y * 0.37) * 1.2));
                                finalColor = scene.cutColor.rgb * mix(0.72, 1.08, stripe);
                            }

                            float opacity = surfaceKind > 1.5 ? 0.28 : 1.0;
                            outColor = vec4(finalColor, opacity);
                        }
                        """u8,
                        ShaderKind.FragmentShader))
            ],
            null);

        var vertexInput = new VertexInput(1, 4)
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
            DepthTestEnable = !upperOverlay,
            DepthWriteEnable = !upperOverlay,
            DepthCompareOp = VkCompareOp.LessOrEqual,
            DepthBoundsTestEnable = false,
            StencilTestEnable = false
        };

        VkPipelineColorBlendAttachmentState blendAttachment = new()
        {
            BlendEnable = upperOverlay,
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

        return _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            new VkGraphicsPipelineCreateInfo
            {
                StageCount = shaderStages.Count,
                Stages = shaderStages,
                VertexInputState = vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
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
