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
                Size = (ByteSize32)(sizeof(float) * 32)
            }
        ];

        return _device.CreatePipelineLayout([], ranges, null);
    }

    private VkPipeline CreateSkyPipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule CompileShader(ReadOnlySpan<byte> source, ShaderKind kind)
        {
            using var spirv = compiler.Compile(
                source, kind, "terrain-sky"u8, "main"u8, options);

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

                        layout(location = 0) out vec2 screenUv;

                        void main()
                        {
                            vec2 p = vec2(
                                float((gl_VertexIndex << 1) & 2),
                                float(gl_VertexIndex & 2));
                            screenUv = p;
                            gl_Position = vec4(p * 2.0 - 1.0, 1.0, 1.0);
                        }
                        """u8,
                        ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec2 screenUv;
                        layout(location = 0) out vec4 outColor;

                        layout(push_constant) uniform SkyPush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 96) vec4 sunDirectionIntensity;
                            layout(offset = 112) vec4 sunColorDaylight;
                        } scene;

                        void main()
                        {
                            float vertical = clamp(screenUv.y, 0.0, 1.0);
                            float daylight = clamp(scene.sunColorDaylight.w, 0.0, 1.0);
                            vec3 zenith = mix(
                                vec3(0.006, 0.012, 0.030),
                                vec3(0.075, 0.145, 0.245),
                                daylight);
                            vec3 horizon = mix(
                                vec3(0.018, 0.030, 0.060),
                                vec3(0.34, 0.40, 0.46),
                                daylight);
                            vec3 sky = mix(zenith, horizon, smoothstep(0.24, 1.0, vertical));

                            vec3 sunDirection = normalize(scene.sunDirectionIntensity.xyz);
                            float cy = cos(scene.yaw);
                            float sy = sin(scene.yaw);
                            vec3 yawSun = vec3(
                                sunDirection.x * cy + sunDirection.z * sy,
                                sunDirection.y,
                                -sunDirection.x * sy + sunDirection.z * cy);
                            float cp = cos(scene.pitch);
                            float sp = sin(scene.pitch);
                            vec3 viewSun = vec3(
                                yawSun.x,
                                yawSun.y * cp - yawSun.z * sp,
                                yawSun.y * sp + yawSun.z * cp);

                            float forward = max(-viewSun.z, 0.0001);
                            vec2 sunNdc = vec2(
                                viewSun.x * 2.25 / (scene.aspectRatio * forward),
                                -viewSun.y * 2.25 / forward);
                            vec2 sunUv = sunNdc * 0.5 + 0.5;
                            vec2 sunDelta = (screenUv - sunUv) * vec2(1.0, 1.55);
                            float sunDisk = 1.0 - smoothstep(0.010, 0.014, length(sunDelta));
                            float sunGlow = exp(-dot(sunDelta, sunDelta) * 36.0);
                            float sunVisible = step(0.0, sunDirection.y) *
                                step(0.0, -viewSun.z);
                            sky += scene.sunColorDaylight.rgb * sunVisible *
                                (sunDisk * 1.25 + sunGlow * 0.28) *
                                scene.sunDirectionIntensity.w;

                            outColor = vec4(sky, 1.0);
                        }
                        """u8,
                        ShaderKind.FragmentShader))
            ],
            null);

        VkPipelineVertexInputStateCreateInfo vertexInput = new();
        VkViewport viewport = new()
        {
            Width = _extent.Width,
            Height = _extent.Height,
            MinDepth = 0.0f,
            MaxDepth = 1.0f
        };
        VkRect2D scissor = new(_extent);
        VkPipelineViewportStateCreateInfo viewportState = new()
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor
        };
        VkPipelineDepthStencilStateCreateInfo depthStencilState = new()
        {
            DepthTestEnable = false,
            DepthWriteEnable = false,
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

        using var skyRasterization = new PtrOwner<VkPipelineRasterizationStateCreateInfo>(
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
                VertexInputState = &vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                ViewportState = &viewportState,
                RasterizationState = skyRasterization,
                MultisampleState = Presets.Multisample.None,
                DepthStencilState = &depthStencilState,
                ColorBlendState = &colorBlendState,
                Layout = _terrainPipelineLayout,
                RenderPass = _renderPass,
                Subpass = 0
            },
            null);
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
                        layout(location = 2) in uint inMaterialFlags;
                        layout(location = 3) in uint inPageMeshIndex;
                        layout(location = 0) out vec3 baseColor;
                        layout(location = 1) out vec3 worldPosition;
                        layout(location = 2) out vec3 surfaceNormal;
                        layout(location = 3) out vec3 renderPosition;
                        layout(location = 4) flat out uint materialFlags;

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


                        vec3 curveToPlanetLocal(vec3 localPosition, float planetRadius)
                        {
                            if (planetRadius <= 0.0)
                                return localPosition;

                            vec2 tangent = localPosition.xz;
                            float surfaceDistance = length(tangent);
                            if (surfaceDistance < 0.0001)
                                return vec3(0.0, localPosition.y, 0.0);

                            float angle = surfaceDistance / planetRadius;
                            float radialDistance = planetRadius + localPosition.y;
                            float tangentScale = radialDistance * sin(angle) / surfaceDistance;
                            return vec3(
                                tangent.x * tangentScale,
                                localPosition.y - 2.0 * radialDistance * sin(angle * 0.5) * sin(angle * 0.5),
                                tangent.y * tangentScale);
                        }

                        vec3 rotateFromRegionCentre(vec3 direction, vec3 localPosition, float planetRadius)
                        {
                            if (planetRadius <= 0.0)
                                return direction;

                            vec2 tangent = localPosition.xz;
                            float surfaceDistance = length(tangent);
                            if (surfaceDistance < 0.0001)
                                return direction;

                            float angle = surfaceDistance / planetRadius;
                            vec3 surfaceUp = normalize(vec3(
                                tangent.x * sin(angle) / surfaceDistance,
                                cos(angle),
                                tangent.y * sin(angle) / surfaceDistance));
                            vec3 axis = cross(vec3(0.0, 1.0, 0.0), surfaceUp);
                            float axisLength = length(axis);
                            if (axisLength < 0.000001)
                                return direction;

                            axis /= axisLength;
                            float sinAngle = sin(angle);
                            float cosAngle = cos(angle);
                            return direction * cosAngle +
                                cross(axis, direction) * sinAngle +
                                axis * dot(axis, direction) * (1.0 - cosAngle);
                        }

                        void main()
                        {
                            // Prefer the GPU indirect firstInstance mask. Devices
                            // without drawIndirectFirstInstance use the push-constant fallback.
                            uint pageMask = uint(gl_InstanceIndex);
                            if (pageMask == 0u)
                                pageMask = floatBitsToUint(scene.detailYBounds.w);
                            if (inPageMeshIndex != 0xffffffffu &&
                                (pageMask & (1u << inPageMeshIndex)) == 0u)
                            {
                                gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
                                return;
                            }

                            worldPosition = inPosition;
                            float planetRadius = scene.detailYBounds.z;
                            renderPosition = curveToPlanetLocal(inPosition, planetRadius);
                            vec3 renderTarget = curveToPlanetLocal(scene.cameraTarget.xyz, planetRadius);
                            vec3 relativePosition = renderPosition - renderTarget;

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

                            // World-space normals must remain in the same basis as
                            // worldPosition, cameraPosition and directional lighting.
                            surfaceNormal = normalize(
                                rotateFromRegionCentre(inNormal, inPosition, planetRadius));
                            baseColor = scene.terrainColor.rgb;
                            materialFlags = inMaterialFlags;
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
                        layout(location = 3) in vec3 renderPosition;
                        layout(location = 0) out vec4 outColor;
                        layout(location = 4) flat in uint materialFlags;

                        vec3 materialTint(uint materialId)
                        {
                            switch (materialId)
                            {
                                case 1u: return vec3(1.0, 1.0, 1.0);
                                case 2u: return vec3(0.78, 0.62, 0.40);
                                case 3u: return vec3(0.62, 0.72, 0.82);
                                case 4u: return vec3(2.6, 0.62, 0.08);
                                case 5u: return vec3(2.6, 2.1, 0.15);
                                case 6u: return vec3(0.2, 2.5, 3.2);
                                default: return vec3(0.88, 0.88, 0.88);
                            }
                        }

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
                            layout(offset = 96) vec4 sunDirectionIntensity;
                            layout(offset = 112) vec4 sunColorDaylight;
                        } scene;


                        vec3 curveToPlanetLocal(vec3 localPosition, float planetRadius)
                        {
                            if (planetRadius <= 0.0)
                                return localPosition;

                            vec2 tangent = localPosition.xz;
                            float surfaceDistance = length(tangent);
                            if (surfaceDistance < 0.0001)
                                return vec3(0.0, localPosition.y, 0.0);

                            float angle = surfaceDistance / planetRadius;
                            float radialDistance = planetRadius + localPosition.y;
                            float tangentScale = radialDistance * sin(angle) / surfaceDistance;
                            return vec3(
                                tangent.x * tangentScale,
                                localPosition.y - 2.0 * radialDistance * sin(angle * 0.5) * sin(angle * 0.5),
                                tangent.y * tangentScale);
                        }

                        vec3 rotateFromRegionCentre(vec3 direction, vec3 localPosition, float planetRadius)
                        {
                            if (planetRadius <= 0.0)
                                return direction;

                            vec2 tangent = localPosition.xz;
                            float surfaceDistance = length(tangent);
                            if (surfaceDistance < 0.0001)
                                return direction;

                            float angle = surfaceDistance / planetRadius;
                            vec3 surfaceUp = normalize(vec3(
                                tangent.x * sin(angle) / surfaceDistance,
                                cos(angle),
                                tangent.y * sin(angle) / surfaceDistance));
                            vec3 axis = cross(vec3(0.0, 1.0, 0.0), surfaceUp);
                            float axisLength = length(axis);
                            if (axisLength < 0.000001)
                                return direction;

                            axis /= axisLength;
                            float sinAngle = sin(angle);
                            float cosAngle = cos(angle);
                            return direction * cosAngle +
                                cross(axis, direction) * sinAngle +
                                axis * dot(axis, direction) * (1.0 - cosAngle);
                        }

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
                            float planetRadius = scene.detailYBounds.z;
                            vec3 cameraPosition = curveToPlanetLocal(scene.cameraTarget.xyz + vec3(
                                -scene.cameraDistance * cos(scene.pitch) * sin(scene.yaw),
                                scene.cameraDistance * sin(scene.pitch),
                                scene.cameraDistance * cos(scene.pitch) * cos(scene.yaw)),
                                planetRadius);
                            vec3 viewDirection = normalize(cameraPosition - renderPosition);

                            // The gradient can oppose the triangle winding on thin
                            // shells and cave walls. Orient the lighting normal toward
                            // the viewer so those surfaces do not disappear into shadow.
                            if (dot(facingNormal, viewDirection) < 0.0)
                                facingNormal = -facingNormal;

                            vec3 localUp = normalize(
                                rotateFromRegionCentre(vec3(0.0, 1.0, 0.0), worldPosition, planetRadius));
                            vec3 lightDirection = normalize(
                                rotateFromRegionCentre(scene.sunDirectionIntensity.xyz, worldPosition, planetRadius));
                            vec3 fillDirection = normalize(
                                rotateFromRegionCentre(vec3(0.62, 0.28, -0.73), worldPosition, planetRadius));
                            float normalSun = dot(facingNormal, lightDirection);
                            float wrappedSun = max((normalSun + 0.24) / 1.24, 0.0);
                            float daylight = clamp(scene.sunColorDaylight.w, 0.0, 1.0);
                            float directIntensity = max(scene.sunDirectionIntensity.w, 0.0);
                            float hemisphere = clamp(dot(facingNormal, localUp) * 0.5 + 0.5, 0.0, 1.0);

                            vec3 skyAmbient = mix(
                                vec3(0.025, 0.035, 0.065),
                                vec3(0.18, 0.23, 0.29),
                                daylight) * mix(0.72, 1.08, hemisphere);
                            vec3 groundBounce = mix(
                                vec3(0.12, 0.095, 0.075),
                                vec3(0.045, 0.055, 0.070),
                                hemisphere);
                            vec3 sunColor = scene.sunColorDaylight.rgb;
                            vec3 fillColor = vec3(0.40, 0.52, 0.68) *
                                max(dot(facingNormal, fillDirection), 0.0) *
                                (0.12 + daylight * 0.16);
                            vec3 illumination =
                                skyAmbient + groundBounce * 0.24 +
                                sunColor * (wrappedSun * directIntensity) + fillColor;

                            vec3 halfDirection = normalize(
                                lightDirection + viewDirection + vec3(0.0001));
                            float specular = pow(
                                max(dot(facingNormal, halfDirection), 0.0),
                                44.0) * max(normalSun, 0.0) * 0.075;
                            float rim = pow(
                                1.0 - max(dot(facingNormal, viewDirection), 0.0),
                                3.0) * 0.085;

                            float altitude = smoothstep(16.0, 92.0, worldPosition.y);
                            vec3 altitudeTint = mix(
                                vec3(1.035, 0.985, 0.915),
                                vec3(0.84, 0.92, 1.04),
                                altitude);
                            float exposedRock = smoothstep(
                                0.24, 0.88, 1.0 - abs(dot(facingNormal, localUp)));
                            vec3 rockTint = mix(
                                vec3(1.0),
                                vec3(0.88, 0.93, 0.99),
                                exposedRock * 0.20);

                            vec3 materialColor = materialTint(materialFlags & 0xFFFFu);
                            vec3 shadedColor = baseColor * materialColor * illumination *
                                altitudeTint * rockTint +
                                sunColor * specular +
                                vec3(0.24, 0.34, 0.48) * rim;
                            if (!frontFace)
                                shadedColor *= vec3(0.90, 0.94, 1.0);

                            float distanceToCamera = length(cameraPosition - renderPosition);
                            float fogAmount = smoothstep(220.0, 1800.0, distanceToCamera) * 0.66;
                            vec3 dayFog = mix(
                                vec3(0.265, 0.325, 0.370),
                                vec3(0.085, 0.135, 0.215),
                                clamp(viewDirection.y * 0.5 + 0.5, 0.0, 1.0));
                            vec3 atmosphericFog = mix(
                                vec3(0.020, 0.032, 0.060), dayFog, daylight);
                            shadedColor = mix(shadedColor, atmosphericFog, fogAmount);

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
                        layout(location = 1) out vec2 wirePositionXZ;
                        layout(location = 2) flat out vec2 cameraPositionXZ;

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
                            layout(offset = 112) float wireRadiusMeters;
                        } scene;

                        vec3 curveToPlanetLocal(vec3 localPosition, float planetRadius)
                        {
                            if (planetRadius <= 0.0)
                                return localPosition;

                            vec2 tangent = localPosition.xz;
                            float surfaceDistance = length(tangent);
                            if (surfaceDistance < 0.0001)
                                return vec3(0.0, localPosition.y, 0.0);

                            float angle = surfaceDistance / planetRadius;
                            float radialDistance = planetRadius + localPosition.y;
                            float tangentScale = radialDistance * sin(angle) / surfaceDistance;
                            return vec3(
                                tangent.x * tangentScale,
                                localPosition.y - 2.0 * radialDistance * sin(angle * 0.5) * sin(angle * 0.5),
                                tangent.y * tangentScale);
                        }

                        void main()
                        {
                            worldPosition = inPosition;
                            float planetRadius = scene.detailYBounds.z;
                            vec3 renderPosition = curveToPlanetLocal(inPosition, planetRadius);
                            vec3 renderTarget = curveToPlanetLocal(scene.cameraTarget.xyz, planetRadius);
                            vec3 relativePosition = renderPosition - renderTarget;

                            float cy = cos(scene.yaw);
                            float sy = sin(scene.yaw);
                            vec3 yawPosition = vec3(
                                relativePosition.x * cy + relativePosition.z * sy,
                                relativePosition.y,
                                -relativePosition.x * sy + relativePosition.z * cy
                            );

                            float cp = cos(scene.pitch);
                            float sp = sin(scene.pitch);
                            wirePositionXZ = renderPosition.xz;
                            vec3 cameraPosition = renderTarget + vec3(
                                -sy * scene.cameraDistance * cp,
                                scene.cameraDistance * sp,
                                cy * scene.cameraDistance * cp);
                            cameraPositionXZ = cameraPosition.xz;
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
                        layout(location = 1) in vec2 wirePositionXZ;
                        layout(location = 2) flat in vec2 cameraPositionXZ;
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
                            layout(offset = 112) float wireRadiusMeters;
                        } scene;

                        void main()
                        {
                            if (scene.wireRadiusMeters > 0.0)
                            {
                                vec2 radiusDelta = wirePositionXZ - cameraPositionXZ;
                                if (dot(radiusDelta, radiusDelta) >
                                    scene.wireRadiusMeters * scene.wireRadiusMeters)
                                    discard;
                            }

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

    private VkPipeline CreateTerrainGpuRegularWirePipeline(bool depthTest)
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule CompileShader(ReadOnlySpan<byte> source, ShaderKind kind)
        {
            using var spirv = compiler.Compile(
                source, kind, "terrain-gpu-wire"u8, "main"u8, options);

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
                        layout(location = 3) in uint inPageMeshIndex;
                        layout(location = 0) out vec3 worldPosition;
                        layout(location = 1) out vec3 barycentric;
                        layout(location = 2) out vec2 wirePositionXZ;
                        layout(location = 3) flat out vec2 cameraPositionXZ;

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
                            layout(offset = 112) float wireRadiusMeters;
                        } scene;

                        vec3 curveToPlanetLocal(vec3 localPosition, float planetRadius)
                        {
                            if (planetRadius <= 0.0)
                                return localPosition;

                            vec2 tangent = localPosition.xz;
                            float surfaceDistance = length(tangent);
                            if (surfaceDistance < 0.0001)
                                return vec3(0.0, localPosition.y, 0.0);

                            float angle = surfaceDistance / planetRadius;
                            float radialDistance = planetRadius + localPosition.y;
                            float tangentScale = radialDistance * sin(angle) / surfaceDistance;
                            return vec3(
                                tangent.x * tangentScale,
                                localPosition.y - 2.0 * radialDistance * sin(angle * 0.5) * sin(angle * 0.5),
                                tangent.y * tangentScale);
                        }

                        void main()
                        {
                            // Prefer the GPU indirect firstInstance mask. Devices
                            // without drawIndirectFirstInstance use the push-constant fallback.
                            uint pageMask = uint(gl_InstanceIndex);
                            if (pageMask == 0u)
                                pageMask = floatBitsToUint(scene.detailYBounds.w);
                            if (inPageMeshIndex != 0xffffffffu &&
                                (pageMask & (1u << inPageMeshIndex)) == 0u)
                            {
                                gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
                                return;
                            }

                            worldPosition = inPosition;
                            int triangleVertex = gl_VertexIndex % 3;
                            barycentric = triangleVertex == 0
                                ? vec3(1.0, 0.0, 0.0)
                                : (triangleVertex == 1
                                    ? vec3(0.0, 1.0, 0.0)
                                    : vec3(0.0, 0.0, 1.0));
                            float planetRadius = scene.detailYBounds.z;
                            vec3 renderPosition = curveToPlanetLocal(inPosition, planetRadius);
                            vec3 renderTarget = curveToPlanetLocal(scene.cameraTarget.xyz, planetRadius);
                            vec3 relativePosition = renderPosition - renderTarget;

                            float cy = cos(scene.yaw);
                            float sy = sin(scene.yaw);
                            vec3 yawPosition = vec3(
                                relativePosition.x * cy + relativePosition.z * sy,
                                relativePosition.y,
                                -relativePosition.x * sy + relativePosition.z * cy
                            );

                            float cp = cos(scene.pitch);
                            float sp = sin(scene.pitch);
                            wirePositionXZ = renderPosition.xz;
                            vec3 cameraPosition = renderTarget + vec3(
                                -sy * scene.cameraDistance * cp,
                                scene.cameraDistance * sp,
                                cy * scene.cameraDistance * cp);
                            cameraPositionXZ = cameraPosition.xz;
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
                        layout(location = 1) in vec3 barycentric;
                        layout(location = 2) in vec2 wirePositionXZ;
                        layout(location = 3) flat in vec2 cameraPositionXZ;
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
                            layout(offset = 112) float wireRadiusMeters;
                        } scene;

                        void main()
                        {
                            if (scene.wireRadiusMeters > 0.0)
                            {
                                vec2 radiusDelta = wirePositionXZ - cameraPositionXZ;
                                if (dot(radiusDelta, radiusDelta) >
                                    scene.wireRadiusMeters * scene.wireRadiusMeters)
                                    discard;
                            }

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
                            float edgeDistance = min(barycentric.x, min(barycentric.y, barycentric.z));
                            float edgeWidth = max(fwidth(edgeDistance) * 1.5, 0.0001);
                            float edgeAlpha = 1.0 - smoothstep(edgeWidth * 0.4, edgeWidth, edgeDistance);
                            if (edgeAlpha < 0.08)
                                discard;
                            outColor = vec4(edgeColor, 1.0);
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
