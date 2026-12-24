using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// CPU Transvoxel fallback and GPU packet-capture adapter for the camera-driven LOD pipeline.
/// GPU mode returns only source/page metadata; regular and transition topology are
/// emitted by compute. CPU geometry buffers are used only when the GPU backend is disabled.
/// </summary>
internal sealed class TerrainLodTransvoxelMesher
{
    private readonly TerrainLodRegularMesher _regular = new();
    private readonly TerrainLodTransitionMesher _transition = new();
    private readonly TerrainLodMeshBuffers _buffers = new();

    public TerrainLodMeshPacket? Build(
        TerrainTileSnapshot snapshot,
        TerrainLodDrawCommand command,
        int chunkCells = 32)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _buffers.Clear();

        using TerrainLodChunkSamples samples = TerrainLodChunkSamples.Capture(
            snapshot, command.Node, chunkCells, command.TransitionMask);

        long extractionStarted = TerrainDiagnostics.BeginStage();
        bool gpuRegularMeshing = TerrainGpuSourceSampleBlock.MeshEnabled;
        if (!gpuRegularMeshing && !HasSurfaceSamples(samples))
        {
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.SurfaceExtraction,
                extractionStarted);
            return null;
        }

        if (!gpuRegularMeshing)
        {
            _regular.Generate(samples, _buffers);
            for (int face = 0; face < 6; face++)
            {
                if ((command.TransitionMask & (1 << face)) != 0)
                    _transition.Generate(samples, (TerrainCubeFace)face, _buffers);
            }
        }

        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.SurfaceExtraction,
            extractionStarted);

        TerrainGpuSourceSampleBlock? gpuSourceSamples =
            TerrainGpuSourceSampleBlock.MeshEnabled
                ? samples.DetachMainForGpuMeshing()
                : TerrainGpuSourceSampleBlock.CaptureEnabled
                    ? samples.DetachMainForGpuClassification()
                    : null;

        if (_buffers.IsEmpty && gpuSourceSamples is null)
            return null;

        // The GPU backend owns both regular and transition topology. Do not
        // materialize empty CPU vertex/index arrays or run meshoptimizer for it.
        if (gpuRegularMeshing && gpuSourceSamples is not null)
        {
            ulong gpuHash = unchecked(
                (gpuSourceSamples.GeometryHash ^ 14695981039346656037UL) *
                1099511628211UL);
            return new TerrainLodMeshPacket(
                command.Node,
                command.TransitionMask,
                [],
                [],
                [],
                [],
                [],
                snapshot.Version,
                gpuHash)
            {
                GpuSourceSamples = gpuSourceSamples
            };
        }

        Vector3[] positions = _buffers.Positions.ToArray();
        Vector3[] normals = _buffers.Normals.ToArray();
        uint[] indices = new uint[_buffers.Indices.Count];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = checked((uint)_buffers.Indices[i]);
        ushort[] materials = _buffers.MaterialIds.ToArray();
        ushort[] flags = _buffers.Flags.ToArray();
        ulong hash = CalculateHash(positions, normals, indices, materials, flags);
        if (gpuSourceSamples is { GeometryHash: not 0 } gpuGeometry)
            hash = unchecked((hash ^ gpuGeometry.GeometryHash) * 1099511628211UL);

        return new TerrainLodMeshPacket(
            command.Node,
            command.TransitionMask,
            positions,
            normals,
            indices,
            materials,
            flags,
            snapshot.Version,
            hash)
        {
            GpuSourceSamples = gpuSourceSamples
        };
    }

    private static bool HasSurfaceSamples(TerrainLodChunkSamples samples)
    {
        bool hasSolid = false;
        bool hasAir = false;

        for (int i = 0; i < samples.MainSampleCount; i++)
        {
            float value = samples.Main[i];
            if (value < 0f) hasSolid = true;
            else hasAir = true;

            if (hasSolid && hasAir)
                return true;
        }

        for (int face = 0; face < 6; face++)
        {
            float[]? sheet = samples.FaceSheets[face];
            if (sheet is null)
                continue;

            for (int i = 0; i < samples.FaceSheetSampleCount; i++)
            {
                float value = sheet[i];
                if (value < 0f) hasSolid = true;
                else hasAir = true;

                if (hasSolid && hasAir)
                    return true;
            }
        }

        return false;
    }

    private static ulong CalculateHash(
        Vector3[] positions,
        Vector3[] normals,
        uint[] indices,
        ushort[] materials,
        ushort[] flags)
    {
        ulong hash = 14695981039346656037UL;
        static void Mix(ref ulong value, uint item)
        {
            value ^= item;
            value *= 1099511628211UL;
        }

        foreach (Vector3 p in positions)
        {
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(p.X));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(p.Y));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(p.Z));
        }

        foreach (Vector3 n in normals)
        {
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(n.X));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(n.Y));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(n.Z));
        }

        foreach (uint index in indices)
            Mix(ref hash, index);

        for (int i = 0; i < materials.Length; i++)
        {
            Mix(ref hash, materials[i]);
            Mix(ref hash, flags[i]);
        }

        return hash;
    }
}

/// <summary>
/// Lengyel regular-cell mesher (modified Marching Cubes), adapted to System.Numerics
/// and RimClone's signed density/material source. Reuse tables avoid triangle soup.
/// </summary>
internal sealed class TerrainLodRegularMesher
{
    private int[] _currentDeck = [];
    private int[] _previousDeck = [];
    private int _deckCells;
    private readonly int[] _cellVertexIndices = new int[12];
    private readonly float[] _cornerDistance = new float[8];

    public void Generate(TerrainLodChunkSamples samples, TerrainLodMeshBuffers output)
    {
        int n = samples.ChunkCells;
        if (_deckCells != n)
        {
            _currentDeck = new int[n * n * 4];
            _previousDeck = new int[n * n * 4];
            _deckCells = n;
        }

        for (int z = 0; z < n; z++)
        {
            (_currentDeck, _previousDeck) = (_previousDeck, _currentDeck);
            Array.Fill(_currentDeck, -1);

            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                ProcessCell(samples, output, x, y, z);
        }
    }

    private void ProcessCell(
        TerrainLodChunkSamples samples,
        TerrainLodMeshBuffers output,
        int x,
        int y,
        int z)
    {
        int caseCode = 0;
        for (int corner = 0; corner < 8; corner++)
        {
            float d = samples.MainAt(
                x + 1 + (corner & 1),
                y + 1 + ((corner >> 1) & 1),
                z + 1 + ((corner >> 2) & 1));
            _cornerDistance[corner] = d;
            if (d < 0f)
                caseCode |= 1 << corner;
        }

        if (caseCode == 0 || caseCode == 255)
            return;

        TerrainLodDataTables.RegularCellData cellData =
            TerrainLodDataTables.RegularCellDataFor(caseCode);
        int[] vertexData = TerrainLodDataTables.RegularVertexData[caseCode];

        int vertexCount = cellData.GetVertexCount();
        int triangleCount = cellData.GetTriangleCount();
        for (int v = 0; v < vertexCount; v++)
            _cellVertexIndices[v] = ResolveVertex(samples, output, x, y, z, vertexData[v]);

        GetCellMaterial(samples, x, y, z, out ushort material, out ushort flags);
        for (int t = 0; t < triangleCount; t++)
        {
            int i0 = _cellVertexIndices[cellData.VertexIndex[t * 3]];
            int i1 = _cellVertexIndices[cellData.VertexIndex[t * 3 + 1]];
            int i2 = _cellVertexIndices[cellData.VertexIndex[t * 3 + 2]];
            if (TerrainLodGeometry.IsDegenerate(
                    output.Positions[i0], output.Positions[i1], output.Positions[i2]))
                continue;

            output.AddTriangle(i0, i1, i2, material, flags, flip: false);
        }
    }

    private int ResolveVertex(
        TerrainLodChunkSamples samples,
        TerrainLodMeshBuffers output,
        int x,
        int y,
        int z,
        int code)
    {
        int v0 = (code >> 4) & 0x0F;
        int v1 = code & 0x0F;
        float d0 = _cornerDistance[v0];
        float d1 = _cornerDistance[v1];

        if (d1 == 0f)
            return ResolveCornerVertex(samples, output, x, y, z, v1, v0, v1, d0, d1);
        if (d0 == 0f)
            return ResolveCornerVertex(samples, output, x, y, z, v0, v0, v1, d0, d1);

        int direction = (code >> 12) & 0x0F;
        int slot = (code >> 8) & 0x0F;

        if ((direction & 8) != 0)
        {
            int index = CreateVertex(samples, output, x, y, z, v0, v1, d0, d1);
            _currentDeck[(y * _deckCells + x) * 4 + slot] = index;
            return index;
        }

        int reused = TryReuse(x, y, z, direction, slot);
        return reused >= 0
            ? reused
            : CreateVertex(samples, output, x, y, z, v0, v1, d0, d1);
    }

    private int ResolveCornerVertex(
        TerrainLodChunkSamples samples,
        TerrainLodMeshBuffers output,
        int x,
        int y,
        int z,
        int corner,
        int v0,
        int v1,
        float d0,
        float d1)
    {
        int direction = corner ^ 7;
        if (direction == 0)
        {
            int deckIndex = (y * _deckCells + x) * 4;
            if (_currentDeck[deckIndex] >= 0)
                return _currentDeck[deckIndex];

            int index = CreateVertex(samples, output, x, y, z, v0, v1, d0, d1);
            _currentDeck[deckIndex] = index;
            return index;
        }

        int reused = TryReuse(x, y, z, direction, 0);
        return reused >= 0
            ? reused
            : CreateVertex(samples, output, x, y, z, v0, v1, d0, d1);
    }

    private int TryReuse(int x, int y, int z, int direction, int slot)
    {
        int dx = direction & 1;
        int dy = (direction >> 1) & 1;
        int dz = (direction >> 2) & 1;
        x -= dx;
        y -= dy;

        if (x < 0 || y < 0 || z - dz < 0)
            return -1;

        int[] deck = dz != 0 ? _previousDeck : _currentDeck;
        return deck[(y * _deckCells + x) * 4 + slot];
    }

    private static int CreateVertex(
        TerrainLodChunkSamples samples,
        TerrainLodMeshBuffers output,
        int x,
        int y,
        int z,
        int v0,
        int v1,
        float d0,
        float d1)
    {
        int step = samples.LodStep;
        Vector3 p0 = new(
            (x + (v0 & 1)) * step,
            (y + ((v0 >> 1) & 1)) * step,
            (z + ((v0 >> 2) & 1)) * step);
        Vector3 p1 = new(
            (x + (v1 & 1)) * step,
            (y + ((v1 >> 1) & 1)) * step,
            (z + ((v1 >> 2) & 1)) * step);

        float t = d0 / (d0 - d1);
        Vector3 localPosition = p0 + t * (p1 - p0);
        Vector3 g0 = samples.GradientAt(
            x + 1 + (v0 & 1),
            y + 1 + ((v0 >> 1) & 1),
            z + 1 + ((v0 >> 2) & 1));
        Vector3 g1 = samples.GradientAt(
            x + 1 + (v1 & 1),
            y + 1 + ((v1 >> 1) & 1),
            z + 1 + ((v1 >> 2) & 1));
        Vector3 gradient = g0 + t * (g1 - g0);
        Vector3 normal = gradient.LengthSquared() > 1e-12f
            ? Vector3.Normalize(gradient)
            : Vector3.UnitY;

        localPosition = TerrainLodGeometry.ApplySecondaryShift(
            localPosition, normal, samples.TransitionMask, samples.ChunkCells, step);

        int index = output.Positions.Count;
        output.Positions.Add(samples.ToWorld(localPosition));
        output.Normals.Add(normal);
        return index;
    }

    private static void GetCellMaterial(
        TerrainLodChunkSamples samples,
        int x,
        int y,
        int z,
        out ushort material,
        out ushort flags)
    {
        int step = samples.LodStep;
        for (int corner = 0; corner < 8; corner++)
        {
            if (samples.MainAt(
                    x + 1 + (corner & 1),
                    y + 1 + ((corner >> 1) & 1),
                    z + 1 + ((corner >> 2) & 1)) >= 0f)
                continue;

            int sx = samples.MinVoxelX + (x + (corner & 1)) * step;
            int sy = samples.MinVoxelY + (y + ((corner >> 1) & 1)) * step;
            int sz = samples.MinVoxelZ + (z + ((corner >> 2) & 1)) * step;
            material = samples.GetMaterial(sx, sy, sz);
            flags = samples.GetFlags(sx, sy, sz);
            return;
        }

        material = 1;
        flags = 0;
    }
}

/// <summary>Lengyel's 13-point transition-cell mesher, one face sheet at a time.</summary>
internal sealed class TerrainLodTransitionMesher
{
    private static readonly int[] CaseWeight = { 0x01, 0x02, 0x04, 0x80, 0x100, 0x08, 0x40, 0x20, 0x10 };
    private static readonly int[] LocU = { 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 2, 0, 2 };
    private static readonly int[] LocV = { 0, 0, 0, 1, 1, 1, 2, 2, 2, 0, 0, 2, 2 };
    private const int ReuseSlots = 10;

    private int[] _currentRow = [];
    private int[] _previousRow = [];
    private int _rowCells;
    private Vector3[] _fineGradientCache = [];
    private bool[] _fineGradientValid = [];
    private readonly int[] _cellVertexIndices = new int[12];
    private readonly float[] _locDistance = new float[13];

    private TerrainLodChunkSamples _samples = null!;
    private TerrainLodMeshBuffers _output = null!;
    private float[] _sheet = [];
    private int _sheetPoints;
    private int _fineStep;
    private int _axisN;
    private int _axisU;
    private int _axisV;
    private int _planeLocal;
    private bool _basisFlipsWinding;

    public void Generate(
        TerrainLodChunkSamples samples,
        TerrainCubeFace face,
        TerrainLodMeshBuffers output)
    {
        float[]? sheet = samples.FaceSheets[(int)face];
        if (sheet is null || samples.Node.Lod == 0)
            return;

        _samples = samples;
        _output = output;
        _sheet = sheet;

        int n = samples.ChunkCells;
        _sheetPoints = 2 * n + 1;
        _fineStep = samples.LodStep >> 1;
        _axisN = face.Axis();
        _axisU = _axisN == 0 ? 1 : 0;
        _axisV = _axisN == 2 ? 1 : 2;
        _planeLocal = face.IsPositive() ? n * samples.LodStep : 0;
        _basisFlipsWinding =
            face == TerrainCubeFace.PositiveX ||
            face == TerrainCubeFace.NegativeY ||
            face == TerrainCubeFace.PositiveZ;

        if (_rowCells != n)
        {
            _currentRow = new int[n * ReuseSlots];
            _previousRow = new int[n * ReuseSlots];
            _rowCells = n;
        }

        int gradientCount = _sheetPoints * _sheetPoints;
        if (_fineGradientCache.Length < gradientCount)
        {
            _fineGradientCache = new Vector3[gradientCount];
            _fineGradientValid = new bool[gradientCount];
        }
        Array.Clear(_fineGradientValid, 0, gradientCount);

        for (int cy = 0; cy < n; cy++)
        {
            (_currentRow, _previousRow) = (_previousRow, _currentRow);
            Array.Fill(_currentRow, -1);
            for (int cx = 0; cx < n; cx++)
                ProcessCell(cx, cy);
        }
    }

    private void ProcessCell(int cx, int cy)
    {
        int caseCode = 0;
        for (int loc = 0; loc < 9; loc++)
        {
            float d = _sheet[
                (2 * cx + LocU[loc]) +
                (2 * cy + LocV[loc]) * _sheetPoints];
            _locDistance[loc] = d;
            if (d < 0f)
                caseCode |= CaseWeight[loc];
        }

        if (caseCode == 0 || caseCode == 511)
            return;

        _locDistance[9] = _locDistance[0];
        _locDistance[10] = _locDistance[2];
        _locDistance[11] = _locDistance[6];
        _locDistance[12] = _locDistance[8];

        int classIndex = TerrainLodDataTables.TransitionCellClass[caseCode];
        bool inverted = (classIndex & 0x80) != 0;
        TerrainLodDataTables.TransitionCellData cellData =
            TerrainLodDataTables.TransitionCellDataTable[classIndex & 0x7F];
        int[] vertexData = TerrainLodDataTables.TransitionVertexData[caseCode];

        int vertexCount = cellData.GetVertexCount();
        int triangleCount = cellData.GetTriangleCount();
        for (int v = 0; v < vertexCount; v++)
            _cellVertexIndices[v] = ResolveVertex(cx, cy, vertexData[v]);

        GetFaceCellMaterial(cx, cy, out ushort material, out ushort flags);
        bool flip = inverted ^ _basisFlipsWinding;

        for (int t = 0; t < triangleCount; t++)
        {
            int i0 = _cellVertexIndices[cellData.VertexIndex[t * 3]];
            int i1 = _cellVertexIndices[cellData.VertexIndex[t * 3 + 1]];
            int i2 = _cellVertexIndices[cellData.VertexIndex[t * 3 + 2]];
            if (TerrainLodGeometry.IsDegenerate(
                    _output.Positions[i0], _output.Positions[i1], _output.Positions[i2]))
                continue;
            _output.AddTriangle(i0, i1, i2, material, flags, flip);
        }
    }

    private int ResolveVertex(int cx, int cy, int code)
    {
        int l0 = (code >> 4) & 0x0F;
        int l1 = code & 0x0F;
        float d0 = _locDistance[l0];
        float d1 = _locDistance[l1];

        if (d1 == 0f)
            return ResolveOnLocation(cx, cy, l1, l0, l1, d0, d1);
        if (d0 == 0f)
            return ResolveOnLocation(cx, cy, l0, l0, l1, d0, d1);

        int direction = (code >> 12) & 0x0F;
        int slot = (code >> 8) & 0x0F;

        if ((direction & 8) != 0)
        {
            int index = CreateVertex(cx, cy, l0, l1, d0, d1);
            _currentRow[cx * ReuseSlots + slot] = index;
            return index;
        }

        if ((direction & 4) != 0)
            return CreateVertex(cx, cy, l0, l1, d0, d1);

        int reused = TryReuse(cx, cy, direction, slot);
        return reused >= 0 ? reused : CreateVertex(cx, cy, l0, l1, d0, d1);
    }

    private int ResolveOnLocation(
        int cx,
        int cy,
        int location,
        int l0,
        int l1,
        float d0,
        float d1)
    {
        int cornerCode = TerrainLodDataTables.TransitionCornerData[location];
        int direction = (cornerCode >> 4) & 0x0F;
        int slot = cornerCode & 0x0F;

        if ((direction & 4) != 0)
            return CreateVertex(cx, cy, l0, l1, d0, d1);

        if ((direction & 8) != 0)
        {
            int deckIndex = cx * ReuseSlots + slot;
            if (_currentRow[deckIndex] >= 0)
                return _currentRow[deckIndex];

            int index = CreateVertex(cx, cy, l0, l1, d0, d1);
            _currentRow[deckIndex] = index;
            return index;
        }

        int reused = TryReuse(cx, cy, direction, slot);
        return reused >= 0 ? reused : CreateVertex(cx, cy, l0, l1, d0, d1);
    }

    private int TryReuse(int cx, int cy, int direction, int slot)
    {
        int dx = direction & 1;
        int dy = (direction >> 1) & 1;
        cx -= dx;
        if (cx < 0 || cy - dy < 0)
            return -1;

        int[] row = dy != 0 ? _previousRow : _currentRow;
        return row[cx * ReuseSlots + slot];
    }

    private int CreateVertex(
        int cx,
        int cy,
        int l0,
        int l1,
        float d0,
        float d1)
    {
        bool halfResolution = l0 >= 9;
        Vector3 p0 = LocationPosition(cx, cy, l0);
        Vector3 p1 = LocationPosition(cx, cy, l1);
        float t = d0 / (d0 - d1);
        Vector3 localPosition = p0 + t * (p1 - p0);

        Vector3 g0 = LocationGradient(cx, cy, l0);
        Vector3 g1 = LocationGradient(cx, cy, l1);
        Vector3 gradient = g0 + t * (g1 - g0);
        Vector3 normal = gradient.LengthSquared() > 1e-12f
            ? Vector3.Normalize(gradient)
            : Vector3.UnitY;

        if (halfResolution)
        {
            localPosition = TerrainLodGeometry.ApplySecondaryShift(
                localPosition,
                normal,
                _samples.TransitionMask,
                _samples.ChunkCells,
                _samples.LodStep);
        }

        int index = _output.Positions.Count;
        _output.Positions.Add(_samples.ToWorld(localPosition));
        _output.Normals.Add(normal);
        return index;
    }

    private void GetFaceCellMaterial(
        int cx,
        int cy,
        out ushort material,
        out ushort flags)
    {
        for (int loc = 0; loc < 9; loc++)
        {
            if (_locDistance[loc] >= 0f)
                continue;

            int u = (2 * cx + LocU[loc]) * _fineStep;
            int v = (2 * cy + LocV[loc]) * _fineStep;
            int x = _samples.MinVoxelX;
            int y = _samples.MinVoxelY;
            int z = _samples.MinVoxelZ;
            SetAxis(ref x, ref y, ref z, _axisN,
                (_axisN == 0 ? _samples.MinVoxelX : _axisN == 1 ? _samples.MinVoxelY : _samples.MinVoxelZ) + _planeLocal);
            SetAxis(ref x, ref y, ref z, _axisU,
                Axis(_samples.MinVoxelX, _samples.MinVoxelY, _samples.MinVoxelZ, _axisU) + u);
            SetAxis(ref x, ref y, ref z, _axisV,
                Axis(_samples.MinVoxelX, _samples.MinVoxelY, _samples.MinVoxelZ, _axisV) + v);

            material = _samples.GetMaterial(x, y, z);
            flags = _samples.GetFlags(x, y, z);
            return;
        }

        material = 1;
        flags = 0;
    }

    private Vector3 LocationPosition(int cx, int cy, int location)
    {
        int u = (2 * cx + LocU[location]) * _fineStep;
        int v = (2 * cy + LocV[location]) * _fineStep;
        Vector3 p = Vector3.Zero;
        p = TerrainLodGeometry.SetAxis(p, _axisU, u);
        p = TerrainLodGeometry.SetAxis(p, _axisV, v);
        p = TerrainLodGeometry.SetAxis(p, _axisN, _planeLocal);
        return p;
    }

    private Vector3 LocationGradient(int cx, int cy, int location)
    {
        int fu = 2 * cx + LocU[location];
        int fv = 2 * cy + LocV[location];

        if (location >= 9)
        {
            int gx = 1;
            int gy = 1;
            int gz = 1;
            SetAxis(ref gx, ref gy, ref gz, _axisU, 1 + fu / 2);
            SetAxis(ref gx, ref gy, ref gz, _axisV, 1 + fv / 2);
            SetAxis(ref gx, ref gy, ref gz, _axisN,
                1 + (_planeLocal == 0 ? 0 : _samples.ChunkCells));
            return _samples.GradientAt(gx, gy, gz);
        }

        int cacheIndex = fu + fv * _sheetPoints;
        if (_fineGradientValid[cacheIndex])
            return _fineGradientCache[cacheIndex];

        int vx = _samples.MinVoxelX;
        int vy = _samples.MinVoxelY;
        int vz = _samples.MinVoxelZ;
        SetAxis(ref vx, ref vy, ref vz, _axisU,
            Axis(_samples.MinVoxelX, _samples.MinVoxelY, _samples.MinVoxelZ, _axisU) + fu * _fineStep);
        SetAxis(ref vx, ref vy, ref vz, _axisV,
            Axis(_samples.MinVoxelX, _samples.MinVoxelY, _samples.MinVoxelZ, _axisV) + fv * _fineStep);
        SetAxis(ref vx, ref vy, ref vz, _axisN,
            Axis(_samples.MinVoxelX, _samples.MinVoxelY, _samples.MinVoxelZ, _axisN) + _planeLocal);

        Vector3 gradient = new(
            _samples.SampleFineSigned(vx + _fineStep, vy, vz) -
                _samples.SampleFineSigned(vx - _fineStep, vy, vz),
            _samples.SampleFineSigned(vx, vy + _fineStep, vz) -
                _samples.SampleFineSigned(vx, vy - _fineStep, vz),
            _samples.SampleFineSigned(vx, vy, vz + _fineStep) -
                _samples.SampleFineSigned(vx, vy, vz - _fineStep));

        _fineGradientCache[cacheIndex] = gradient;
        _fineGradientValid[cacheIndex] = true;
        return gradient;
    }

    private static int Axis(int x, int y, int z, int axis) =>
        axis == 0 ? x : axis == 1 ? y : z;

    private static void SetAxis(ref int x, ref int y, ref int z, int axis, int value)
    {
        if (axis == 0) x = value;
        else if (axis == 1) y = value;
        else z = value;
    }
}

/// <summary>
/// The table storage is copied from the MIT-licensed Transvoxel C# reference translation.
/// </summary>
internal static class TerrainLodDataTables
{
    public sealed class RegularCellData
    {
        public readonly int[] VertexIndex = new int[15];
        private readonly int _geometryCounts;

        public RegularCellData(int geometryCounts, params int[] vertexIndex)
        {
            _geometryCounts = geometryCounts;
            vertexIndex.CopyTo(VertexIndex, 0);
        }

        public int GetVertexCount() => _geometryCounts >> 4;
        public int GetTriangleCount() => _geometryCounts & 0xF;
    }

    public sealed class TransitionCellData
    {
        public readonly int[] VertexIndex = new int[36];
        private readonly int _geometryCounts;

        public TransitionCellData(int geometryCounts, params int[] vertexIndex)
        {
            _geometryCounts = geometryCounts;
            vertexIndex.CopyTo(VertexIndex, 0);
        }

        public int GetVertexCount() => _geometryCounts >> 4;
        public int GetTriangleCount() => _geometryCounts & 0xF;
    }

    public static readonly int[] RegularCellClass = BuildRegularCellClass();
    public static readonly int[] TransitionCellClass = BuildTransitionCellClass();
    public static readonly int[] TransitionCornerData = BuildTransitionCornerData();
    public static readonly int[][] RegularVertexData = BuildRegularVertexData();
    public static readonly int[][] TransitionVertexData = BuildTransitionVertexData();
    public static readonly RegularCellData[] RegularCellDataTable = BuildRegularCellData();
    public static readonly TransitionCellData[] TransitionCellDataTable = BuildTransitionCellData();

    public static RegularCellData RegularCellDataFor(int caseCode) =>
        RegularCellDataTable[RegularCellClass[caseCode]];

    private static int[] BuildRegularCellClass() => TransvoxelDataTables.regularCellClass;
    private static int[] BuildTransitionCellClass() => TransvoxelDataTables.transitionCellClass;
    private static int[] BuildTransitionCornerData() => TransvoxelDataTables.transitionCornerData;
    private static int[][] BuildRegularVertexData() => TransvoxelDataTables.regularVertexData;
    private static int[][] BuildTransitionVertexData() => TransvoxelDataTables.transitionVertexData;

    private static RegularCellData[] BuildRegularCellData()
    {
        var source = TransvoxelDataTables.regularCellData;
        var result = new RegularCellData[source.Length];
        for (int i = 0; i < source.Length; i++)
            result[i] = new RegularCellData(source[i].geometryCounts, source[i].vertexIndex);
        return result;
    }

    private static TransitionCellData[] BuildTransitionCellData()
    {
        var source = TransvoxelDataTables.transitionCellData;
        var result = new TransitionCellData[source.Length];
        for (int i = 0; i < source.Length; i++)
            result[i] = new TransitionCellData(source[i].geometryCounts, source[i].vertexIndex);
        return result;
    }
}
