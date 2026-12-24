using System.Collections;

namespace UnityExplorer.Runtime
{
    /// <summary>Reads non-readable mesh positions from the GPU without blocking the Designer update loop.</summary>
    internal sealed class DesignerMeshReadback : IDisposable
    {
        private sealed class Pending
        {
            internal Mesh Mesh;
            internal object Buffer, Request;
            internal int Count, Stride, Offset, Format;
            internal bool Indices, UV;
            internal IndexRange[] Ranges;
        }

        private struct IndexRange { internal int Start, Count, BaseVertex; }

        private readonly Dictionary<Mesh, Vector3[]> cache = new();
        private readonly Queue<Mesh> queued = new();
        private readonly Dictionary<Mesh, int[]> indexCache = new();
        private readonly Queue<Mesh> indexQueued = new();
        private readonly Dictionary<Mesh, Vector2[]> uvCache = new();
        private readonly Queue<Mesh> uvQueued = new();
        private readonly List<Pending> pending = new();
        private bool queueIndicesNext;
        private bool warningLogged;
        private const int MaxPending = 3;
        private const int MaxBytes = 64 * 1024 * 1024;

        internal Vector3[] GetVertices(Mesh mesh)
        {
            if (!mesh) return null;
            if (cache.TryGetValue(mesh, out Vector3[] result)) return result;
            cache.Add(mesh, null);
            try
            {
                PropertyInfo readable = typeof(Mesh).GetProperty("isReadable", BindingFlags.Public | BindingFlags.Instance);
                if (readable != null && (bool)readable.GetValue(mesh, null))
                    return cache[mesh] = mesh.vertices;
                queued.Enqueue(mesh);
            }
            catch (Exception ex) { Warn(ex); }
            return null;
        }

        internal int[] GetTriangles(Mesh mesh)
        {
            if (!mesh) return null;
            if (indexCache.TryGetValue(mesh, out int[] result)) return result;
            indexCache.Add(mesh, null);
            try
            {
                PropertyInfo readable = typeof(Mesh).GetProperty("isReadable", BindingFlags.Public | BindingFlags.Instance);
                if (readable != null && (bool)readable.GetValue(mesh, null))
                {
                    var triangles = new List<int>();
                    MethodInfo topology = typeof(Mesh).GetMethod("GetTopology", new[] { typeof(int) });
                    for (int i = 0; i < mesh.subMeshCount; i++)
                        if (topology == null || topology.Invoke(mesh, new object[] { i }).ToString() == "Triangles")
                            triangles.AddRange(mesh.GetTriangles(i));
                    return indexCache[mesh] = triangles.ToArray();
                }
                indexQueued.Enqueue(mesh);
            }
            catch (Exception ex) { Warn(ex); }
            return null;
        }

        internal Vector2[] GetUV(Mesh mesh)
        {
            if (!mesh) return null;
            if (uvCache.TryGetValue(mesh, out Vector2[] result)) return result;
            uvCache.Add(mesh, null);
            try
            {
                PropertyInfo readable = typeof(Mesh).GetProperty("isReadable", BindingFlags.Public | BindingFlags.Instance);
                if (readable != null && (bool)readable.GetValue(mesh, null)) return uvCache[mesh] = mesh.uv;
                Type attribute = typeof(Mesh).Assembly.GetType("UnityEngine.Rendering.VertexAttribute");
                MethodInfo has = typeof(Mesh).GetMethod("HasVertexAttribute");
                if (attribute == null || has == null || !(bool)has.Invoke(mesh, new[] { Enum.ToObject(attribute, 4) }))
                    return uvCache[mesh] = new Vector2[0];
                uvQueued.Enqueue(mesh);
            }
            catch (Exception ex) { Warn(ex); }
            return null;
        }

        internal bool IsPending(Mesh mesh)
            => mesh && (queued.Contains(mesh) || indexQueued.Contains(mesh) || uvQueued.Contains(mesh) || pending.Any(job => job.Mesh == mesh));

        internal void Update()
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                Pending job = pending[i];
                try
                {
                    Type type = job.Request.GetType();
                    if (!(bool)type.GetProperty("done").GetValue(job.Request, null)) continue;
                    if ((bool)type.GetProperty("hasError").GetValue(job.Request, null))
                        throw new InvalidOperationException("GPU mesh readback failed.");
                    MethodInfo getData = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .First(m => m.Name == "GetData" && m.IsGenericMethodDefinition).MakeGenericMethod(typeof(byte));
                    object native = getData.Invoke(job.Request, new object[] { 0 });
                    byte[] bytes = (byte[])native.GetType().GetMethod("ToArray", Type.EmptyTypes).Invoke(native, null);
                    if (job.Indices)
                    {
                        var indices = new List<int>();
                        foreach (IndexRange range in job.Ranges)
                        {
                            if ((long)(range.Start + range.Count) * job.Stride > bytes.Length)
                                throw new InvalidOperationException("GPU index buffer is shorter than expected.");
                            for (int n = 0; n < range.Count; n++)
                            {
                                int pos = (range.Start + n) * job.Stride;
                                int value = job.Stride == 2 ? BitConverter.ToUInt16(bytes, pos) : checked((int)BitConverter.ToUInt32(bytes, pos));
                                indices.Add(checked(value + range.BaseVertex));
                            }
                        }
                        if (job.Mesh) indexCache[job.Mesh] = indices.ToArray();
                    }
                    else if (job.UV)
                    {
                        if (bytes.Length < job.Count * job.Stride) throw new InvalidOperationException("GPU UV buffer is shorter than expected.");
                        int size = job.Format == 0 ? 4 : job.Format == 1 || job.Format == 4 || job.Format == 5 ? 2 : 1;
                        var uv = new Vector2[job.Count];
                        for (int v = 0; v < uv.Length; v++)
                        {
                            int offset = v * job.Stride + job.Offset;
                            uv[v] = new Vector2(ReadAttribute(bytes, offset, job.Format), ReadAttribute(bytes, offset + size, job.Format));
                        }
                        if (job.Mesh) uvCache[job.Mesh] = uv;
                    }
                    else
                    {
                        if (bytes.Length < job.Count * job.Stride) throw new InvalidOperationException("GPU mesh buffer is shorter than expected.");
                        var vertices = new Vector3[job.Count];
                        int elementSize = job.Format == 0 ? 4 : 2;
                        for (int v = 0; v < vertices.Length; v++)
                        {
                            int offset = v * job.Stride + job.Offset;
                            vertices[v] = new Vector3(ReadNumber(bytes, offset, job.Format),
                                ReadNumber(bytes, offset + elementSize, job.Format), ReadNumber(bytes, offset + 2 * elementSize, job.Format));
                        }
                        if (job.Mesh) cache[job.Mesh] = vertices;
                    }
                }
                catch (Exception ex) { Warn(ex); }
                finally
                {
                    bool done = true;
                    try { done = (bool)job.Request.GetType().GetProperty("done").GetValue(job.Request, null); } catch { }
                    if (done)
                    {
                        (job.Buffer as IDisposable)?.Dispose();
                        pending.RemoveAt(i);
                    }
                }
            }
            if (pending.Count >= MaxPending || (queued.Count == 0 && indexQueued.Count == 0 && uvQueued.Count == 0)) return;
            bool readIndices = indexQueued.Count > 0 && (queued.Count == 0 || queueIndicesNext);
            queueIndicesNext = !readIndices;
            bool readUV = !readIndices && queued.Count == 0 && uvQueued.Count > 0;
            Mesh mesh = readIndices ? indexQueued.Dequeue() : readUV ? uvQueued.Dequeue() : queued.Dequeue();
            if (!mesh) return;
            object buffer = null;
            try
            {
                Type meshType = typeof(Mesh);
                if (readIndices)
                {
                    StartIndexReadback(mesh, meshType);
                    return;
                }
                Type attributeType = meshType.Assembly.GetType("UnityEngine.Rendering.VertexAttribute")
                    ?? throw new NotSupportedException("Mesh vertex layout API is unavailable.");
                object position = Enum.ToObject(attributeType, readUV ? 4 : 0);
                int stream = (int)meshType.GetMethod("GetVertexAttributeStream").Invoke(mesh, new[] { position });
                int offset = (int)meshType.GetMethod("GetVertexAttributeOffset").Invoke(mesh, new[] { position });
                int dimension = (int)meshType.GetMethod("GetVertexAttributeDimension").Invoke(mesh, new[] { position });
                int format = Convert.ToInt32(meshType.GetMethod("GetVertexAttributeFormat").Invoke(mesh, new[] { position }));
                int stride = (int)meshType.GetMethod("GetVertexBufferStride").Invoke(mesh, new object[] { stream });
                int count = mesh.vertexCount;
                int size = format == 0 ? 4 : format == 1 || (readUV && (format == 4 || format == 5)) ? 2 : readUV && (format == 2 || format == 3) ? 1 : 0;
                int components = readUV ? 2 : 3;
                if (size == 0 || dimension < components || count <= 0 || stride <= 0 || offset < 0 || offset + size * components > stride || (long)count * stride > MaxBytes)
                    throw new NotSupportedException("Unsupported mesh vertex format or buffer size.");
                buffer = meshType.GetMethod("GetVertexBuffer", new[] { typeof(int) }).Invoke(mesh, new object[] { stream });
                if (buffer == null) throw new InvalidOperationException("Mesh vertex buffer is unavailable.");
                Type readback = meshType.Assembly.GetType("UnityEngine.Rendering.AsyncGPUReadback")
                    ?? throw new NotSupportedException("Async GPU readback is unavailable.");
                MethodInfo requestMethod = readback.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == "Request" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType.IsInstanceOfType(buffer));
                object request = requestMethod.Invoke(null, new[] { buffer, null });
                pending.Add(new Pending { Mesh = mesh, Buffer = buffer, Request = request, Count = count, Stride = stride, Offset = offset, Format = format, UV = readUV });
                buffer = null;
            }
            catch (Exception ex) { Warn(ex); }
            finally { (buffer as IDisposable)?.Dispose(); }
        }

        private void StartIndexReadback(Mesh mesh, Type meshType)
        {
            object buffer = null;
            try
            {
                MethodInfo getSubMesh = meshType.GetMethod("GetSubMesh", new[] { typeof(int) })
                    ?? throw new NotSupportedException("Mesh submesh metadata is unavailable.");
                var ranges = new List<IndexRange>();
                int maximum = 0;
                for (int i = 0; i < mesh.subMeshCount; i++)
                {
                    object descriptor = getSubMesh.Invoke(mesh, new object[] { i });
                    Type descriptorType = descriptor.GetType();
                    if (descriptorType.GetProperty("topology").GetValue(descriptor, null).ToString() != "Triangles") continue;
                    var range = new IndexRange {
                        Start = (int)descriptorType.GetProperty("indexStart").GetValue(descriptor, null),
                        Count = (int)descriptorType.GetProperty("indexCount").GetValue(descriptor, null),
                        BaseVertex = (int)descriptorType.GetProperty("baseVertex").GetValue(descriptor, null)
                    };
                    if (range.Start < 0 || range.Count < 0 || range.Count % 3 != 0 || (long)range.Start + range.Count > int.MaxValue)
                        throw new InvalidOperationException("Invalid submesh index range.");
                    maximum = Math.Max(maximum, range.Start + range.Count);
                    ranges.Add(range);
                }
                if (ranges.Count == 0) { indexCache[mesh] = new int[0]; return; }
                int format = Convert.ToInt32(meshType.GetProperty("indexFormat").GetValue(mesh, null));
                int indexSize = format == 0 ? 2 : format == 1 ? 4 : 0;
                if (indexSize == 0 || (long)maximum * indexSize > MaxBytes) throw new NotSupportedException("Unsupported mesh index format or size.");
                buffer = meshType.GetMethod("GetIndexBuffer", Type.EmptyTypes).Invoke(mesh, null);
                if (buffer == null) throw new InvalidOperationException("Mesh index buffer is unavailable.");
                Type readback = meshType.Assembly.GetType("UnityEngine.Rendering.AsyncGPUReadback")
                    ?? throw new NotSupportedException("Async GPU readback is unavailable.");
                MethodInfo requestMethod = readback.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == "Request" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType.IsInstanceOfType(buffer));
                object request = requestMethod.Invoke(null, new[] { buffer, null });
                pending.Add(new Pending { Mesh = mesh, Buffer = buffer, Request = request, Indices = true,
                    Stride = indexSize, Ranges = ranges.ToArray() });
                buffer = null;
            }
            finally { (buffer as IDisposable)?.Dispose(); }
        }

        private static float ReadAttribute(byte[] bytes, int offset, int format)
        {
            if (format == 2) return bytes[offset] / 255f;
            if (format == 3) return Math.Max(-1f, unchecked((sbyte)bytes[offset]) / 127f);
            if (format == 4) return BitConverter.ToUInt16(bytes, offset) / 65535f;
            if (format == 5) return Math.Max(-1f, BitConverter.ToInt16(bytes, offset) / 32767f);
            return ReadNumber(bytes, offset, format);
        }

        private static float ReadNumber(byte[] bytes, int offset, int format)
        {
            if (format == 0) return BitConverter.ToSingle(bytes, offset);
            int bits = BitConverter.ToUInt16(bytes, offset);
            int exponent = (bits >> 10) & 31, mantissa = bits & 1023;
            float value = exponent == 0 ? (float)(mantissa * Math.Pow(2, -24)) :
                exponent == 31 ? (mantissa == 0 ? float.PositiveInfinity : float.NaN) :
                (float)((1.0 + mantissa / 1024.0) * Math.Pow(2, exponent - 15));
            return (bits & 0x8000) == 0 ? value : -value;
        }

        private void Warn(Exception ex)
        {
            if (warningLogged) return;
            warningLogged = true;
            ExplorerCore.LogWarning("Designer mesh readback: " + (ex.InnerException?.Message ?? ex.Message));
        }

        public void Dispose()
        {
            foreach (Pending job in pending)
            {
                try { job.Request.GetType().GetMethod("WaitForCompletion").Invoke(job.Request, null); }
                catch (Exception ex) { Warn(ex); }
                finally { (job.Buffer as IDisposable)?.Dispose(); }
            }
            pending.Clear();
            queued.Clear();
            indexQueued.Clear();
            uvQueued.Clear();
            cache.Clear();
            indexCache.Clear();
            uvCache.Clear();
        }
    }
}
