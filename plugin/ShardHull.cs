using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ShardJump
{
    // Swaps the Shard's hull parts for copies with the booster nozzles cut into them.
    // The meshes are the game's own, cut and rebuilt offline (tools/build_hull.py), and ship inside this DLL.
    // Materials stay the game's: the nozzle insides use the hull texture, so nothing new needs loading.
    internal static class ShardHull
    {
        private static readonly Dictionary<string, Mesh> cache = new Dictionary<string, Mesh>();

        internal static void Apply(Ship ship)
        {
            int done = 0;
            foreach (string part in NozzleTable.HullParts)
            {
                var mesh = Load(part);
                if (mesh == null) continue;
                foreach (var mf in ship.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf.name != part || mf.sharedMesh == null || mf.sharedMesh.name != "corvette1_" + part) continue;
                    var mr = mf.GetComponent<MeshRenderer>();
                    if (mr != null && mr.sharedMaterials.Length < mesh.subMeshCount) continue;
                    mf.sharedMesh = mesh;
                    done++;
                    break;
                }
            }
            if (done != NozzleTable.HullParts.Length)
                Plugin.Log.LogWarning($"booster nozzles: {done}/{NozzleTable.HullParts.Length} hull parts replaced on {ship.name}");
        }

        private static Mesh Load(string part)
        {
            if (cache.TryGetValue(part, out var m)) return m;
            m = null;
            using (var s = typeof(ShardHull).Assembly.GetManifestResourceStream($"ShardJump.hull_{part}.bin"))
            {
                if (s == null) Plugin.Log.LogError($"hull mesh {part} is missing from the DLL");
                else
                {
                    var r = new BinaryReader(s);
                    if (new string(r.ReadChars(4)) != "SJH1") { Plugin.Log.LogError($"hull mesh {part} is not readable"); }
                    else
                    {
                        int n = r.ReadInt32(), subs = r.ReadInt32();
                        var pos = new Vector3[n]; var nrm = new Vector3[n]; var uv = new Vector2[n];
                        for (int i = 0; i < n; i++) pos[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        for (int i = 0; i < n; i++) nrm[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        for (int i = 0; i < n; i++) uv[i] = new Vector2(r.ReadSingle(), r.ReadSingle());
                        m = new Mesh { name = "corvette1_" + part + "_boosters" };
                        if (n > 65000) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                        m.vertices = pos; m.normals = nrm; m.uv = uv;
                        m.subMeshCount = subs;
                        for (int k = 0; k < subs; k++)
                        {
                            int c = r.ReadInt32();
                            var idx = new int[c];
                            for (int i = 0; i < c; i++) idx[i] = r.ReadInt32();
                            m.SetTriangles(idx, k);
                        }
                        m.RecalculateTangents();
                        m.RecalculateBounds();
                    }
                }
            }
            cache[part] = m;
            return m;
        }
    }
}
