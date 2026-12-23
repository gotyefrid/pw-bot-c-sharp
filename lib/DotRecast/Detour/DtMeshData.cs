/*
Copyright (c) 2009-2010 Mikko Mononen memon@inside.org
recast4j copyright (c) 2015-2019 Piotr Piastucki piotr@jtilia.org
DotRecast Copyright (c) 2023-2024 Choi Ikpil ikpil@naver.com

This software is provided 'as-is', without any express or implied
warranty.  In no event will the authors be held liable for any damages
arising from the use of this software.
Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:
1. The origin of this software must not be misrepresented; you must not
 claim that you wrote the original software. If you use this software
 in a product, an acknowledgment in the product documentation would be
 appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
 misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
*/

using DotRecast.Core.Numerics;

namespace DotRecast.Detour
{
    public class DtMeshData
    {
        public DtMeshHeader header; //< The tile header.
        public DtPoly[] polys; //< The tile polygons. [Size: dtMeshHeader::polyCount]
        public float[] verts; //< The tile vertices. [(x, y, z) * dtMeshHeader::vertCount] 
        public DtPolyDetail[] detailMeshes; //< The tile's detail sub-meshes. [Size: dtMeshHeader::detailMeshCount]

        /// The detail mesh's unique vertices. [(x, y, z) * dtMeshHeader::detailVertCount]
        public float[] detailVerts;

        /// The detail mesh's triangles. [(vertA, vertB, vertC, triFlags) * dtMeshHeader::detailTriCount].
        /// See dtDetailTriEdgeFlags and dtGetDetailTriEdgeFlags.
        public int[] detailTris;

        /// The tile bounding volume nodes. [Size: dtMeshHeader::bvNodeCount]
        /// (Will be null if bounding volumes are disabled.)
        public DtBVNode[] bvTree;

        public DtOffMeshConnection[] offMeshCons; //< The tile off-mesh connections. [Size: dtMeshHeader::offMeshConCount]

        // Notes: коробки (min x, y, z, max x, y, z): первая — весь кусок, дальше — многоугольники пола по порядку. Вершины пола после
        // сборки не меняются, а перебор без bvTree считал их границы заново на каждый конец перехода. null — считать на месте
        public float[] polyBounds;

        internal void CalcPolyBounds()
        {
            float[] all = new float[(header.offMeshBase + 1) * 6];
            for (int k = 0; k < 3; ++k)
            {
                all[k] = float.MaxValue;
                all[k + 3] = float.MinValue;
            }

            for (int i = 0; i < header.offMeshBase; ++i)
            {
                DtPoly p = polys[i];
                for (int k = 0; k < 3; ++k)
                {
                    float min = float.MaxValue, max = float.MinValue;
                    for (int j = 0; j < p.vertCount; ++j)
                    {
                        float v = verts[p.verts[j] * 3 + k];
                        min = v < min ? v : min;
                        max = v > max ? v : max;
                    }

                    all[(i + 1) * 6 + k] = min;
                    all[(i + 1) * 6 + k + 3] = max;
                    all[k] = min < all[k] ? min : all[k];
                    all[k + 3] = max > all[k + 3] ? max : all[k + 3];
                }
            }

            polyBounds = all;
        }

        /// Notes: задевает ли коробка запроса многоугольник пола i; i = -1 — хоть какой-то (весь кусок)
        internal bool OverlapsPoly(int i, in RcVec3f qmin, in RcVec3f qmax)
        {
            float[] b = polyBounds;
            int o = (i + 1) * 6;
            return !(qmin.X > b[o + 3] || qmax.X < b[o] || qmin.Y > b[o + 4] || qmax.Y < b[o + 1] || qmin.Z > b[o + 5] || qmax.Z < b[o + 2]);
        }
    }
}