namespace RimClone.Engine.Graphics;

internal static class TerrainGpuProceduralSdfShader
{
    internal const uint Revision = 7;

    internal static ReadOnlySpan<byte> Source =>
        """
        #version 450

        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0, std430) buffer SourceSamples
        {
            uint sourceWords[];
        };

        layout(set = 0, binding = 5, std430) readonly buffer SourcePageTable
        {
            uint sourcePageTableWords[];
        };

        layout(set = 0, binding = 8, std430) readonly buffer SourcePages
        {
            uint sourcePageWords[];
        };

        struct TerrainSourceNode
        {
            uint cells;
            uint points;
            uint minX;
            uint minY;
            uint minZ;
            uint step;
            uint originXBits;
            uint originYBits;
            uint originZBits;
            uint spacingBits;
            uint transitionMask;
            uint hasEditOverrides;
            uint widthMetersBits;
            uint depthMetersBits;
            uint widthSamples;
            uint heightSamples;
            uint depthSamples;
            uint evaluateSdf;
            uint blocksX;
            uint blocksY;
            uint blocksZ;
            uint sourceTableGeneration;
            uint sourceVersionLow;
            uint sourceVersionHigh;
            uint nodeGeneration;
            uint pageCount;
            uint sourceSampleOffset;
            uint pageMeshIndex;
            uint outputCapacity;
        };

        layout(set = 0, binding = 9, std430) readonly buffer SourceNodeBuffer
        {
            TerrainSourceNode nodes[];
        };
        #define params (nodes[gl_WorkGroupID.y])

        const uint SOURCE_PAGE_WORDS = 12288u;
        const uint SOURCE_PAGE_SLOT_BITS = 10u;
        const uint SOURCE_PAGE_SLOT_MASK = 1023u;
        const uint SOURCE_PAGE_TABLE_HEADER_WORDS = 4u;
        const uint SOURCE_PAGE_GENERATION_WORD_OFFSET = 1024u * SOURCE_PAGE_WORDS;

        uint findEditedPageDataOffset(int voxelX, int voxelY, int voxelZ)
        {
            if (params.pageCount == 0u ||
                params.sourceTableGeneration == 0u ||
                params.nodeGeneration == 0u ||
                sourcePageTableWords[0] != params.sourceTableGeneration)
                return 0xffffffffu;

            uint blockX = uint(voxelX) / 16u;
            uint blockY = uint(voxelY) / 16u;
            uint blockZ = uint(voxelZ) / 16u;
            if (blockX >= params.blocksX ||
                blockY >= params.blocksY ||
                blockZ >= params.blocksZ)
                return 0xffffffffu;

            uint key = blockX + params.blocksX * (blockY + params.blocksY * blockZ);
            uint packedPage = sourcePageTableWords[
                SOURCE_PAGE_TABLE_HEADER_WORDS + key];
            if (packedPage == 0u)
                return 0xffffffffu;

            uint pageSlot = packedPage & SOURCE_PAGE_SLOT_MASK;
            uint expectedGeneration = packedPage >> SOURCE_PAGE_SLOT_BITS;
            if (sourcePageWords[SOURCE_PAGE_GENERATION_WORD_OFFSET + pageSlot] !=
                expectedGeneration)
                return 0xffffffffu;

            return pageSlot * SOURCE_PAGE_WORDS;
        }

        float lerpTerrain(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        float fadeTerrain(float t)
        {
            return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
        }

        float smoothStepTerrain(float edge0, float edge1, float value)
        {
            float t = clamp((value - edge0) / (edge1 - edge0), 0.0, 1.0);
            return t * t * (3.0 - 2.0 * t);
        }

        uint arithmeticShiftRight(uint value, uint shift)
        {
            uint shifted = value >> shift;
            if ((value & 0x80000000u) != 0u)
                shifted |= (~0u) << (32u - shift);
            return shifted;
        }

        uint hashGradient(int x, int y, int seed)
        {
            // Unsigned arithmetic gives the exact modulo-2^32 overflow of
            // TerrainNoise.HashGradient without GLSL signed-overflow UB.
            uint hash =
                uint(x) * 374761393u ^
                uint(y) * 668265263u ^
                uint(seed) * 1442695041u;
            hash = (hash ^ arithmeticShiftRight(hash, 13u)) * 1274126177u;
            return hash ^ arithmeticShiftRight(hash, 16u);
        }

        float gradientDot(int x, int y, float dx, float dy, int seed)
        {
            uint gradient = hashGradient(x, y, seed) & 7u;
            const float diagonal = 0.70710678;
            if (gradient == 0) return dx;
            if (gradient == 1) return -dx;
            if (gradient == 2) return dy;
            if (gradient == 3) return -dy;
            if (gradient == 4) return (dx + dy) * diagonal;
            if (gradient == 5) return (-dx + dy) * diagonal;
            if (gradient == 6) return (dx - dy) * diagonal;
            return (-dx - dy) * diagonal;
        }

        float perlinNoise(float x, float y, int seed)
        {
            int x0 = int(floor(x));
            int y0 = int(floor(y));
            float tx = x - float(x0);
            float ty = y - float(y0);
            float u = fadeTerrain(tx);
            float v = fadeTerrain(ty);
            float n00 = gradientDot(x0, y0, tx, ty, seed);
            float n10 = gradientDot(x0 + 1, y0, tx - 1.0, ty, seed);
            float n01 = gradientDot(x0, y0 + 1, tx, ty - 1.0, seed);
            float n11 = gradientDot(x0 + 1, y0 + 1, tx - 1.0, ty - 1.0, seed);
            return clamp(lerpTerrain(
                lerpTerrain(n00, n10, u),
                lerpTerrain(n01, n11, u),
                v) * 1.41421356, -1.0, 1.0);
        }

        float fractalNoise(float x, float y, float baseFrequency, int seed)
        {
            float total = 0.0;
            float amplitude = 1.0;
            float amplitudeSum = 0.0;
            float frequency = baseFrequency;
            for (int octave = 0; octave < 3; octave++)
            {
                total += perlinNoise(
                    x * frequency,
                    y * frequency,
                    seed + octave * 1013) * amplitude;
                amplitudeSum += amplitude;
                amplitude *= 0.5;
                frequency *= 2.0;
            }
            return total / amplitudeSum;
        }

        float applyMesa(
            float x, float z,
            float centerX, float centerZ,
            float radiusX, float radiusZ,
            float current, float medium, float fine)
        {
            float dx = (x - centerX) / radiusX;
            float dz = (z - centerZ) / radiusZ;
            float distance = sqrt(dx * dx + dz * dz);
            if (distance >= 1.0) return current;

            float top = 73.0 + medium * 2.0 + fine;
            if (distance <= 0.62) return top;
            if (distance <= 0.76)
                return lerpTerrain(top, 24.0, (distance - 0.62) / 0.14);
            if (distance <= 0.88)
                return lerpTerrain(24.0, 13.0, (distance - 0.76) / 0.12);
            return lerpTerrain(13.0, current, (distance - 0.88) / 0.12);
        }

        float applyRimmedBasin(
            float x, float z,
            float centerX, float centerZ,
            float radiusX, float radiusZ,
            float current, float broad, float medium, float fine)
        {
            float dx = (x - centerX) / radiusX;
            float dz = (z - centerZ) / radiusZ;
            float distance = sqrt(dx * dx + dz * dz);
            if (distance >= 1.0) return current;
            if (distance <= 0.52)
                return 6.0 + broad * 2.5 + medium * 1.5 + fine;
            if (distance <= 0.70)
                return lerpTerrain(7.0, 70.0, (distance - 0.52) / 0.18);
            if (distance <= 0.80)
                return lerpTerrain(70.0, 58.0, (distance - 0.70) / 0.10);
            if (distance <= 0.92)
                return lerpTerrain(58.0, 18.0, (distance - 0.80) / 0.12);
            return lerpTerrain(18.0, current, (distance - 0.92) / 0.08);
        }

        float evaluateBaseSolidDistance(float x, float y, float z, float width, float depth)
        {
            float mesaX = width * 0.22;
            float mesaZ = depth * 0.28;
            float mesaRadiusX = width * 0.15;
            float mesaRadiusZ = depth * 0.12;
            float basinX = width * 0.76;
            float basinZ = depth * 0.72;
            float basinRadiusX = width * 0.16;
            float basinRadiusZ = depth * 0.14;
            float mountainX = width * 0.5;
            float mountainZ = depth * 0.5;
            float mountainRadiusX = width * 0.13;
            float mountainRadiusZ = depth * 0.105;

            float warpX = perlinNoise(x * 0.0018, z * 0.0018, 71) * 52.0;
            float warpZ = perlinNoise((x + 311.0) * 0.0018, (z - 173.0) * 0.0018, 73) * 52.0;
            float continental = perlinNoise(x * 0.00135, z * 0.00135, 101);
            float uplift = perlinNoise(
                (x + warpX * 0.35) * 0.0032,
                (z + warpZ * 0.35) * 0.0032, 211);
            float ridgeNoise = perlinNoise(
                (x + warpX) * 0.0048,
                (z + warpZ) * 0.0048, 307);
            float ridge = max(0.0, 1.0 - abs(ridgeNoise) * 2.0);
            float rolling = perlinNoise(
                (x + warpX * 0.25) * 0.010,
                (z + warpZ * 0.25) * 0.010, 401);
            float hills = perlinNoise(
                (x - warpZ * 0.12) * 0.024,
                (z + warpX * 0.12) * 0.024, 509);
            float detail = perlinNoise(x * 0.052, z * 0.052, 607);

            float drainage = perlinNoise(
                (x + warpX * 1.25) * 0.0041,
                (z + warpZ * 1.25) * 0.0041, 701);
            float channel = 1.0 - smoothStepTerrain(0.015, 0.18, abs(drainage));
            channel *= channel;
            float floodplain = 1.0 - smoothStepTerrain(0.045, 0.23, abs(drainage));

            float height =
                37.0 +
                continental * 10.5 +
                uplift * 7.0 +
                pow(ridge, 2.3) * 13.0 +
                rolling * 4.2 +
                hills * 2.3 +
                detail * 0.8 -
                channel * 9.5 -
                floodplain * 1.8;

            float rangeT = (x - width * 0.67) / (width * 0.24);
            if (abs(rangeT) < 1.15)
            {
                float crestZ =
                    depth * (0.205 + rangeT * 0.12) +
                    sin(rangeT * 5.5) * 38.0 +
                    warpZ * 0.28;
                float ridgeDistance = abs(z - crestZ);
                float rangeEnvelope =
                    1.0 - smoothStepTerrain(0.82, 1.15, abs(rangeT));
                float rangeMask = 1.0 - smoothStepTerrain(18.0, 205.0, ridgeDistance);
                float fractured = abs(perlinNoise(
                    (x + warpX) * 0.008,
                    (z + warpZ) * 0.008, 907));
                height += rangeMask * rangeEnvelope *
                    (9.0 + fractured * 13.0 + ridge * 3.5);
            }

            float volcanoDx = (x - width * 0.16) / 220.0;
            float volcanoDz = (z - depth * 0.74) / 185.0;
            float volcanoDistance = sqrt(volcanoDx * volcanoDx + volcanoDz * volcanoDz);
            if (volcanoDistance < 1.3)
            {
                float coneMask = 1.0 - smoothStepTerrain(0.12, 1.3, volcanoDistance);
                float rimMask = 1.0 - smoothStepTerrain(0.78, 1.08, volcanoDistance);
                float craterMask = 1.0 - smoothStepTerrain(0.08, 0.38, volcanoDistance);
                float volcanicNoise = fractalNoise(x, z, 0.0032, 1301);
                height += coneMask * (10.0 + volcanicNoise * 5.0) +
                    rimMask * 8.0 -
                    craterMask * 10.0;
            }

            float mesaDx = (x - mesaX) / mesaRadiusX;
            float mesaDz = (z - mesaZ) / mesaRadiusZ;
            if (mesaDx * mesaDx + mesaDz * mesaDz < 1.0)
                height = applyMesa(
                    x, z, mesaX, mesaZ, mesaRadiusX, mesaRadiusZ,
                    height, rolling, hills + detail * 0.5);

            float basinDx = (x - basinX) / basinRadiusX;
            float basinDz = (z - basinZ) / basinRadiusZ;
            if (basinDx * basinDx + basinDz * basinDz < 1.0)
            {
                float broad = fractalNoise(x, z, 0.00065, 809);
                height = applyRimmedBasin(
                    x, z, basinX, basinZ, basinRadiusX, basinRadiusZ,
                    height, broad, rolling, hills + detail * 0.5);
            }

            float mountainDx = (x - mountainX) / mountainRadiusX;
            float mountainDz = (z - mountainZ) / mountainRadiusZ;
            float mountainDistance = sqrt(mountainDx * mountainDx + mountainDz * mountainDz);
            if (mountainDistance < 1.0)
            {
                float mountainMask = 1.0 - smoothStepTerrain(0.18, 1.0, mountainDistance);
                float ridgePeak = max(0.0, 1.0 - abs(ridgeNoise));
                float spineX = x - mountainX;
                float spineZ = z - mountainZ;
                float spineCenter = spineX * 0.27 + sin(spineX * 0.009) * 18.0;
                float spineDistance = abs(spineZ - spineCenter);
                float spine = 1.0 - smoothStepTerrain(8.0, 86.0, spineDistance);

                float summitWest = 1.0 - smoothStepTerrain(
                    0.0, 160.0,
                    length(vec2(x - (mountainX - 45.0), z - (mountainZ - 30.0))));
                float summitEast = 1.0 - smoothStepTerrain(
                    0.0, 125.0,
                    length(vec2(x - (mountainX + 150.0), z - (mountainZ + 65.0))));
                float summitNorth = 1.0 - smoothStepTerrain(
                    0.0, 110.0,
                    length(vec2(x - (mountainX - 170.0), z - (mountainZ + 130.0))));

                float crownDistance = sqrt(
                    ((spineX - 28.0) / 82.0) * ((spineX - 28.0) / 82.0) +
                    ((spineZ + 16.0) / 68.0) * ((spineZ + 16.0) / 68.0));
                float crown = 1.0 - smoothStepTerrain(0.04, 1.12, crownDistance);
                float crownBreakup = abs(perlinNoise(
                    (x + warpX) * 0.018,
                    (z + warpZ) * 0.018, 1601));

                float mountainHeight =
                    52.0 +
                    mountainMask * 15.0 +
                    pow(ridgePeak, 2.1) * 2.5 +
                    spine * 9.0 +
                    summitWest * 10.0 +
                    summitEast * 7.0 +
                    summitNorth * 5.0 +
                    rolling * 1.1 +
                    hills * 0.6 +
                    crown * (10.0 + crownBreakup * 4.0);
                height = lerpTerrain(height, mountainHeight, mountainMask);
            }

            return clamp(height, 1.0, 99.0) - y;
        }

        float capsuleInterior(vec3 point, vec3 start, vec3 end, float radius)
        {
            vec3 segment = end - start;
            float lengthSquared = dot(segment, segment);
            float t = lengthSquared > 0.0
                ? clamp(dot(point - start, segment) / lengthSquared, 0.0, 1.0)
                : 0.0;
            vec3 closest = start + segment * t;
            return radius - length(point - closest);
        }

        float ellipsoidInterior(vec3 point, vec3 center, vec3 radii)
        {
            vec3 scaled = (point - center) / radii;
            return (1.0 - length(scaled)) * min(radii.x, min(radii.y, radii.z));
        }

        float sampleCaves(vec3 point, float centerX, float centerZ)
        {
            float dx = point.x - centerX;
            float dz = point.z - centerZ;
            float cave = -1e30;

            if (abs(dz) < 56.0 && point.y > 22.0 && point.y < 52.0 && abs(dx) < 745.0)
            {
                cave = max(cave, capsuleInterior(point, vec3(centerX - 735.0, 31.0, centerZ + 12.0), vec3(centerX - 500.0, 36.0, centerZ - 8.0), 6.8));
                cave = max(cave, capsuleInterior(point, vec3(centerX - 500.0, 36.0, centerZ - 8.0), vec3(centerX - 245.0, 43.0, centerZ + 7.0), 5.2));
                cave = max(cave, capsuleInterior(point, vec3(centerX - 245.0, 43.0, centerZ + 7.0), vec3(centerX - 78.0, 40.0, centerZ - 4.0), 5.2));
                cave = max(cave, capsuleInterior(point, vec3(centerX - 78.0, 40.0, centerZ - 4.0), vec3(centerX + 74.0, 37.0, centerZ + 6.0), 5.4));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 74.0, 37.0, centerZ + 6.0), vec3(centerX + 285.0, 43.0, centerZ - 10.0), 5.2));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 285.0, 43.0, centerZ - 10.0), vec3(centerX + 510.0, 36.0, centerZ + 9.0), 5.1));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 510.0, 36.0, centerZ + 9.0), vec3(centerX + 735.0, 31.0, centerZ - 12.0), 6.8));
                cave = max(cave, ellipsoidInterior(point, vec3(centerX, 40.0, centerZ), vec3(23.0, 12.0, 18.0)));

                cave = max(cave, capsuleInterior(point, vec3(centerX - 54.0, 38.0, centerZ + 2.0), vec3(centerX - 67.0, 33.0, centerZ + 36.0), 3.8));
                cave = max(cave, ellipsoidInterior(point, vec3(centerX - 68.0, 32.0, centerZ + 39.0), vec3(11.0, 7.0, 13.0)));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 49.0, 38.0, centerZ + 1.0), vec3(centerX + 60.0, 34.0, centerZ - 34.0), 3.6));
                cave = max(cave, ellipsoidInterior(point, vec3(centerX + 63.0, 33.0, centerZ - 39.0), vec3(12.0, 7.0, 12.0)));
            }

            if (abs(dx) < 155.0 && abs(dz) < 52.0 && point.y > 48.0 && point.y < 77.0)
            {
                cave = max(cave, capsuleInterior(point, vec3(centerX - 132.0, 58.0, centerZ - 8.0), vec3(centerX - 43.0, 65.0, centerZ + 8.0), 4.5));
                cave = max(cave, capsuleInterior(point, vec3(centerX - 43.0, 65.0, centerZ + 8.0), vec3(centerX + 42.0, 62.0, centerZ - 6.0), 4.5));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 42.0, 62.0, centerZ - 6.0), vec3(centerX + 132.0, 68.0, centerZ + 5.0), 4.5));
                cave = max(cave, ellipsoidInterior(point, vec3(centerX, 63.0, centerZ), vec3(25.0, 14.0, 19.0)));

                cave = max(cave, capsuleInterior(point, vec3(centerX - 68.0, 62.0, centerZ + 3.0), vec3(centerX - 78.0, 57.0, centerZ + 31.0), 3.5));
                cave = max(cave, ellipsoidInterior(point, vec3(centerX - 82.0, 56.0, centerZ + 35.0), vec3(10.0, 7.0, 12.0)));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 67.0, 64.0, centerZ - 2.0), vec3(centerX + 78.0, 60.0, centerZ - 30.0), 3.4));
                cave = max(cave, ellipsoidInterior(point, vec3(centerX + 82.0, 59.0, centerZ - 34.0), vec3(10.0, 7.0, 12.0)));
            }

            if (abs(dx) < 120.0 && abs(dz) < 42.0 && point.y > 64.0 && point.y < 92.0)
            {
                cave = max(cave, capsuleInterior(point, vec3(centerX - 92.0, 72.0, centerZ), vec3(centerX - 35.0, 77.0, centerZ + 5.0), 3.8));
                cave = max(cave, capsuleInterior(point, vec3(centerX - 35.0, 77.0, centerZ + 5.0), vec3(centerX + 34.0, 74.0, centerZ - 4.0), 3.8));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 34.0, 74.0, centerZ - 4.0), vec3(centerX + 92.0, 70.0, centerZ + 1.0), 3.8));
                cave = max(cave, ellipsoidInterior(point, vec3(centerX, 76.0, centerZ), vec3(18.0, 8.0, 15.0)));
            }

            if (abs(dx) < 48.0 && abs(dz) < 30.0 && point.y > 34.0 && point.y < 100.0)
            {
                cave = max(cave, capsuleInterior(point, vec3(centerX - 26.0, 40.0, centerZ - 2.0), vec3(centerX - 18.0, 63.0, centerZ - 1.0), 4.6));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 18.0, 63.0, centerZ), vec3(centerX + 18.0, 76.0, centerZ), 4.5));
                cave = max(cave, capsuleInterior(point, vec3(centerX + 1.0, 76.0, centerZ), vec3(centerX + 8.0, 106.0, centerZ + 4.0), 3.8));
            }

            return cave;
        }

        float evaluateDensity(vec3 local, vec3 world, float width, float depth)
        {
            float density = evaluateBaseSolidDistance(local.x, local.y, local.z, width, depth);

            if (abs(density) < 0.65)
                density += perlinNoise(world.x * 0.8, world.z * 0.8, 1207) * 0.12;

            float centerX = width * 0.5;
            float centerZ = depth * 0.5;
            float cliffX = local.x - centerX;
            float cliffZ = local.z - centerZ;
            float cliffSolid = -1e30;
            if (abs(cliffX) < 62.0 && abs(cliffZ) < 10.0 &&
                local.y > 0.0 && local.y < 99.0)
            {
                float wallCenterZ = perlinNoise(cliffX * 0.027, 0.31, 1501) * 1.8;
                float wallTop = 91.0 + perlinNoise(cliffX * 0.025, cliffZ * 0.06, 1517) * 5.0;
                float endDistance = 58.0 - abs(cliffX);
                float faceDistance = 5.4 - abs(cliffZ - wallCenterZ);
                float verticalDistance = min(local.y - 3.0, wallTop - local.y);
                cliffSolid = min(endDistance, min(faceDistance, verticalDistance));
            }

            float caveInterior = sampleCaves(local, centerX, centerZ);
            return min(max(density, cliffSolid), -caveInterior);
        }

        float evaluateSourceVoxel(
            int voxelX,
            int voxelY,
            int voxelZ,
            out uint resolvedMaterialFlags)
        {
            resolvedMaterialFlags = 0u;
            bool inWorld =
                voxelX >= 0 && voxelX < int(params.widthSamples) &&
                voxelY >= 0 && voxelY < int(params.heightSamples) &&
                voxelZ >= 0 && voxelZ < int(params.depthSamples);

            if (voxelX < 0 || voxelX >= int(params.widthSamples) ||
                voxelZ < 0 || voxelZ >= int(params.depthSamples) ||
                voxelY >= int(params.heightSamples))
                return 1.0;

            if (voxelY < 0)
                return -8.0;

            uint pageDataOffset = inWorld && params.hasEditOverrides != 0u
                ? findEditedPageDataOffset(voxelX, voxelY, voxelZ)
                : 0xffffffffu;
            uint localIndex =
                (uint(voxelX) & 15u) +
                ((uint(voxelY) & 15u) * 16u) +
                ((uint(voxelZ) & 15u) * 256u);
            uint overrideOffset = pageDataOffset == 0xffffffffu
                ? 0u
                : pageDataOffset + localIndex * 3u;
            uint presence = pageDataOffset == 0xffffffffu
                ? 0u
                : sourcePageWords[overrideOffset + 2u];

            float signedDensity;
            if ((presence & 1u) != 0u)
            {
                uint densityBits = sourcePageWords[overrideOffset] & 65535u;
                int quantizedDensity = int(densityBits);
                if ((densityBits & 32768u) != 0u)
                    quantizedDensity -= 65536;
                signedDensity = -float(quantizedDensity) * (1.0 / 256.0);
            }
            else
            {
                float spacing = uintBitsToFloat(params.spacingBits);
                float width = uintBitsToFloat(params.widthMetersBits);
                float depth = uintBitsToFloat(params.depthMetersBits);
                vec3 local = vec3(float(voxelX), float(voxelY), float(voxelZ)) * spacing;
                vec3 world = vec3(
                    uintBitsToFloat(params.originXBits) + local.x,
                    uintBitsToFloat(params.originYBits) + local.y,
                    uintBitsToFloat(params.originZBits) + local.z);
                signedDensity = -evaluateDensity(local, world, width, depth);
            }

            if (presence != 0u)
            {
                uint packed = sourcePageWords[overrideOffset + 1u];
                if ((presence & 2u) != 0u)
                    resolvedMaterialFlags |= packed & 65535u;
                if ((presence & 4u) != 0u)
                    resolvedMaterialFlags |= packed & 0xffff0000u;
            }
            return signedDensity;
        }

        void main()
        {
            uint index = gl_GlobalInvocationID.x;
            uint mainSampleCount = params.points * params.points * params.points;
            uint facePoints = params.cells * 2u + 3u;
            uint faceSampleCount = facePoints * facePoints;
            uint activeFaces = uint(bitCount(params.transitionMask));
            uint faceInvocations = activeFaces * 3u * faceSampleCount;
            if (index >= mainSampleCount + faceInvocations ||
                params.evaluateSdf == 0u)
                return;

            int voxelX;
            int voxelY;
            int voxelZ;
            uint destinationSample;
            if (index < mainSampleCount)
            {
                uint x = index % params.points;
                uint y = (index / params.points) % params.points;
                uint z = index / (params.points * params.points);
                voxelX = int(params.minX) + (int(x) - 1) * int(params.step);
                voxelY = int(params.minY) + (int(y) - 1) * int(params.step);
                voxelZ = int(params.minZ) + (int(z) - 1) * int(params.step);
                destinationSample = index;
            }
            else
            {
                uint faceSample = index - mainSampleCount;
                uint samplesPerFace = 3u * faceSampleCount;
                uint faceSlot = faceSample / samplesPerFace;
                uint faceLayerIndex = faceSample - faceSlot * samplesPerFace;
                uint layer = faceLayerIndex / faceSampleCount;
                uint localIndex = faceLayerIndex - layer * faceSampleCount;

                uint face = 0u;
                uint seenFaces = 0u;
                for (uint candidateFace = 0u; candidateFace < 6u; candidateFace++)
                {
                    if ((params.transitionMask & (1u << candidateFace)) == 0u)
                        continue;
                    if (seenFaces == faceSlot)
                    {
                        face = candidateFace;
                        break;
                    }
                    seenFaces++;
                }
                uint u = localIndex % facePoints;
                uint v = localIndex / facePoints;
                uint axisN = face >> 1u;
                uint axisU = axisN == 0u ? 1u : 0u;
                uint axisV = axisN == 2u ? 1u : 2u;
                uint fineStep = max(params.step >> 1u, 1u);

                voxelX = int(params.minX);
                voxelY = int(params.minY);
                voxelZ = int(params.minZ);
                int normalOffset = layer == 1u
                    ? -int(fineStep)
                    : layer == 2u ? int(fineStep) : 0;
                if (axisN == 0u)
                    voxelX += int((face & 1u) * params.cells * params.step) + normalOffset;
                else if (axisN == 1u)
                    voxelY += int((face & 1u) * params.cells * params.step) + normalOffset;
                else
                    voxelZ += int((face & 1u) * params.cells * params.step) + normalOffset;

                int uOffset = (int(u) - 1) * int(fineStep);
                int vOffset = (int(v) - 1) * int(fineStep);
                if (axisU == 0u) voxelX += uOffset;
                else if (axisU == 1u) voxelY += uOffset;
                else voxelZ += uOffset;
                if (axisV == 0u) voxelX += vOffset;
                else if (axisV == 1u) voxelY += vOffset;
                else voxelZ += vOffset;

                destinationSample =
                    mainSampleCount + faceSlot * samplesPerFace +
                    layer * faceSampleCount + localIndex;
            }

            uint resolvedMaterialFlags;
            float signedDensity = evaluateSourceVoxel(
                voxelX, voxelY, voxelZ, resolvedMaterialFlags);
            destinationSample += params.sourceSampleOffset;
            sourceWords[destinationSample * 2u] = floatBitsToUint(signedDensity);
            sourceWords[destinationSample * 2u + 1u] = resolvedMaterialFlags;
        }
        """u8;
}
