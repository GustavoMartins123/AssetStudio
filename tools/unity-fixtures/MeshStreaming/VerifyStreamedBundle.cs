using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEditor;
using UnityEditor.SceneManagement;

public static class VerifyStreamedBundle
{
    static void Require(bool ok,string message) { if(!ok) throw new InvalidDataException(message); }
    static string Sha(byte[] bytes) { using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant(); }
    static bool Preserve => Environment.GetEnvironmentVariable("MESH_PROOF_PRESERVE") == "1";

    static void VerifyGlb(Mesh m)
    {
        var oracle=File.ReadAllBytes(Environment.GetEnvironmentVariable("MESH_PROOF_ORACLE"));
        using (var r=new BinaryReader(new MemoryStream(oracle))) {
            string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();
            var source = Hex(r.ReadBytes(32));
            Require(source == Environment.GetEnvironmentVariable("MESH_PROOF_SOURCE"), "Unexpected GLB reference.");
            Debug.Log("STREAM_SOURCE sparseGLB="+source+" oracle="+Sha(oracle));
            foreach(int j in Preserve ? new[]{0,1,2,-1} : new[]{0,1,-1}) {
                using(var buf=j<0 ? m.GetIndexBuffer() : m.GetVertexBuffer(j)) {
                    var req=AsyncGPUReadback.Request(buf); req.WaitForCompletion();
                    Require(!req.hasError, "GLB audit readback failed.");
                    var hash=Sha(req.GetData<byte>().ToArray());
                    Require(hash==Hex(r.ReadBytes(32)),"Unity buffer differs from independent GLB decode for stream "+j);
                    Debug.Log($"STREAM_EXACT wave stream={j} digest={hash}");
                }
            }
            if (Preserve) {
                Require(r.BaseStream.Position==r.BaseStream.Length,"Unused geometry data.");
                Debug.Log("STREAM_PRESERVED strides=12,8,4");
                return;
            }
            var poses=m.GetBindposes();
            Require(poses.Length==5,"Wrong bind pose count.");
            int badPoses=0;
            for(int p=0;p<poses.Length;p++)
            for(int k=0;k<16;k++) {
                float target=r.ReadSingle();
                if(!(Math.Abs(poses[p][k]-target)<1e-6f)) {
                    ++badPoses;
                    Debug.Log($"STREAM_BADPOSE matrix={p} index={k} actual={poses[p][k]:R} expected={target:R} transposed={poses[p][(k%4)*4+k/4]:R}");
                }
            }
            Debug.Log($"STREAM_POSES wave matrices=5 components=80 errors={badPoses}");
            var counts=m.GetBonesPerVertex();
            var weights=m.GetAllBoneWeights();
            Require(counts.Length==100 && weights.Length==400,"Incomplete native weight arrays.");
            int cursor=0,threes=0,fives=0;
            for(int v=0;v<counts.Length;v++) {
                int expected=r.ReadByte();
                Require(counts[v]==expected, $"Influence count mismatch at {v}.");
                if(expected==3) threes++;
                if(expected==5) fives++;
                float sum=0;
                for(int i=0;i<expected;i++) {
                    int joint=r.ReadByte();
                    float target=r.ReadSingle();
                    var w=weights[cursor++];
                    Require(w.boneIndex==joint && Math.Abs(w.weight-target)<=1.1f/65535f, $"Incorrect joint/weight at {v}[{i}] expected={joint}/{target} got={w.boneIndex}/{w.weight}.");
                    sum+=w.weight;
                }
                Require(Math.Abs(sum-1f)<5f/65535f,"Weight sum mismatch.");
            }
            Debug.Log($"STREAM_SKIN wave influences={cursor} verticesWith3={threes} verticesWith5={fives} verified");
            using(var buf=m.GetBlendShapeBuffer(BlendShapeBufferLayout.PerShape)) {
                Require(buf!=null && buf.IsValid(),"Missing native morph buffer.");
                var req=AsyncGPUReadback.Request(buf); req.WaitForCompletion();
                Require(!req.hasError, "Native morph buffer readback failed.");
                var bytes=req.GetData<byte>().ToArray();
                Debug.Log($"STREAM_MORPH_BUFFER count={buf.count} stride={buf.stride} size={bytes.Length} first={Hex(bytes.Take(40).ToArray())}");
                Require(buf.stride==40, "Unexpected blend shape stride.");
                int start=0;
                for(int shape=0;shape<2;shape++) {
                    int length=r.ReadInt32();
                    var range=m.GetBlendShapeBufferRange(shape);
                    Debug.Log($"STREAM_MORPH_RANGE shape={shape} start={range.startIndex} end={range.endIndex} expected={length}");
                    Require(range.startIndex==start && range.endIndex==start+length-1,"Wrong native morph range.");
                    for(int i=0;i<length;i++) {
                        int offset=(start+i)*40;
                        int vertex=r.ReadInt32();
                        Require(BitConverter.ToInt32(bytes,offset)==vertex,"Morph points at the wrong vertex.");
                        for(int k=0;k<6;k++) {
                            float target=r.ReadSingle(), actual=BitConverter.ToSingle(bytes,offset+4+k*4);
                            Require(Math.Abs(target-actual)<1e-6f,$"Morph {shape} {vertex}[{k}] differs from GLB ({target} vs {actual}).");
                        }
                    }
                    start+=length;
                    Debug.Log($"STREAM_MORPH shape={m.GetBlendShapeName(shape)} deltas={length} verified");
                }
                Require(start==buf.count, "Unexpected trailing morph data.");
            }
            Require(badPoses==0,"Incorrect native bind poses.");
            Require(r.BaseStream.Position==r.BaseStream.Length,"Unused expected data.");
        }
    }
    public static void Run()
    {
        string file = Environment.GetEnvironmentVariable("MESH_PROOF_FILE");
        Debug.Log("STREAM_BEGIN unity="+Application.unityVersion+" file="+file+" sha256="+Sha(File.ReadAllBytes(file)));
        var bundle = AssetBundle.LoadFromFile(file);
        Require(bundle != null,"Unity failed to load the edited bundle.");
        try
        {
            var all = bundle.LoadAllAssets<Mesh>();
            Require(all.Length==3, "Unexpected mesh count.");
            foreach (var m in all) {
                Debug.Log($"STREAM_MESH {m.name} vertices={m.vertexCount} streams={m.vertexBufferCount} readable={m.isReadable} shapes={m.blendShapeCount} submeshes={m.subMeshCount} bounds={m.bounds}");
                Require(m.vertexCount>0 && m.subMeshCount>0 && m.bounds.size.sqrMagnitude>0,"Invalid native mesh metadata.");
                for(int j=0;j<m.subMeshCount;j++) {
                    var s=m.GetSubMesh(j);
                    Debug.Log($"STREAM_SUBMESH {m.name} #{j} indexStart={s.indexStart} count={s.indexCount} baseVertex={s.baseVertex} firstVertex={s.firstVertex} vertices={s.vertexCount} topology={s.topology}");
                    Require(s.indexCount>0 && s.indexCount%3==0 && s.topology==MeshTopology.Triangles,"Invalid native index range.");
                }
                foreach (var a in m.GetVertexAttributes())
                    Debug.Log($"STREAM_ATTRIBUTE {m.name} {a.attribute} stream={a.stream} format={a.format} dimension={a.dimension} offset={m.GetVertexAttributeOffset(a.attribute)} stride={m.GetVertexBufferStride(a.stream)}");
                for(int i=0; i<m.blendShapeCount; ++i)
                    Debug.Log($"STREAM_SHAPE {m.name} {m.GetBlendShapeName(i)} frames={m.GetBlendShapeFrameCount(i)} weight0={m.GetBlendShapeFrameWeight(i,0)}");
            }
            var mesh=all.Single(m=>m.name=="wave");
            Require(mesh.vertexCount==100 && mesh.subMeshCount==1 && mesh.GetIndexCount(0)==486 && mesh.vertexBufferCount==3,"Unexpected edited geometry.");
            var sub=mesh.GetSubMesh(0);
            Require(sub.indexStart==0 && sub.baseVertex==0 && sub.firstVertex==0 && sub.vertexCount==100,"Invalid submesh range.");
            if (Preserve) {
                Require(mesh.GetVertexBufferStride(0)==12 && mesh.GetVertexBufferStride(1)==8 &&
                        mesh.GetVertexBufferStride(2)==4, "Unity changed the original stream layout.");
                Require(mesh.GetVertexAttributeFormat(VertexAttribute.Normal)==VertexAttributeFormat.Float16 &&
                        mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0)==VertexAttributeFormat.Float16 &&
                        mesh.blendShapeCount==0, "Unexpected attributes in preserved wave.");
            } else {
                Require(mesh.HasVertexAttribute(VertexAttribute.Position) && mesh.HasVertexAttribute(VertexAttribute.Normal) && mesh.HasVertexAttribute(VertexAttribute.BlendIndices),"Missing edited attributes.");
                for(int i=0;i<8;i++) Require(mesh.GetVertexAttributeDimension((VertexAttribute)((int)VertexAttribute.TexCoord0+i))==2,"Missing UV channel.");
                Require(mesh.blendShapeCount==2 && mesh.GetBlendShapeName(0)=="Lift" && mesh.GetBlendShapeName(1)=="Curl","Wrong blend shapes.");
            }
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var go = new GameObject("Edited mesh");
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var shader=AssetDatabase.LoadAssetAtPath<Shader>("Assets/ValidateStreamedMesh.shader");
            if(shader!=null) foreach(var msg in ShaderUtil.GetShaderMessages(shader)) Debug.Log("STREAM_SHADER "+msg.message+" line="+msg.line);
            Require(shader!=null && shader.isSupported && !ShaderUtil.ShaderHasError(shader),"Proof shader failed.");
            go.AddComponent<MeshRenderer>().sharedMaterial=new Material(shader);
            var camera=new GameObject("Proof camera").AddComponent<Camera>();
            var b=mesh.bounds;
            float radius=b.extents.magnitude;
            camera.orthographic=true;
            camera.orthographicSize=radius*.91f;
            camera.transform.position=b.center+new Vector3(1.5f,2.2f,-2.85f).normalized*radius*3;
            camera.transform.LookAt(b.center);
            camera.nearClipPlane=radius*.02f;
            camera.farClipPlane=radius*6f;
            camera.clearFlags=CameraClearFlags.SolidColor;
            camera.backgroundColor=new Color(.020f,.030f,.047f,1);
            const int w=1280,h=960;
            var rt=new RenderTexture(w,h,24,RenderTextureFormat.ARGB32);
            camera.targetTexture=rt;
            camera.Render();
            RenderTexture.active=rt;
            var image=new Texture2D(w,h,TextureFormat.RGB24,false);
            image.ReadPixels(new Rect(0,0,w,h),0,0);
            image.Apply();
            var pixels=image.GetPixels32();
            var bg=pixels[0];
            int changed=pixels.Count(p=>Math.Abs(p.r-bg.r)+Math.Abs(p.g-bg.g)+Math.Abs(p.b-bg.b)>24);
            Require(changed>w*h/100 && changed<w*h*95/100,"Rendered image has no identifiable geometry.");
            var png=image.EncodeToPNG();
            Debug.Log($"STREAM_RENDER foreground={changed} width={w} height={h} sha256={Sha(png)}");
            RenderTexture.active=null;
            camera.targetTexture=null;
            rt.Release();
            foreach(var m in all) {
                for(int j=0;j<m.vertexBufferCount;j++)
                    using(var buffer=m.GetVertexBuffer(j)) ValidateBuffer(m,buffer,j);
                using(var buffer=m.GetIndexBuffer()) ValidateBuffer(m,buffer,-1);
            }
            VerifyGlb(mesh);
            File.WriteAllBytes(Path.ChangeExtension(file,"png"),png);
            Debug.Log("STREAM_PASS "+file);
        }
        finally { bundle.Unload(true); }
    }

    static void ValidateBuffer(Mesh mesh, GraphicsBuffer buffer, int stream) {
        Require(buffer!=null && buffer.IsValid(),"Native GPU buffer is invalid.");
        var request=AsyncGPUReadback.Request(buffer);
        request.WaitForCompletion();
        Require(!request.hasError,"Native GPU readback failed.");
        var bytes=request.GetData<byte>().ToArray();
        Require(bytes.Any(b=>b!=0),"Empty native buffer.");
        Debug.Log($"STREAM_BUFFER {mesh.name} stream={stream} bytes={bytes.Length} sha256={Sha(bytes)}");
        if(stream<0) {
            foreach(int j in Enumerable.Range(0,mesh.subMeshCount)) {
                var s=mesh.GetSubMesh(j);
                for(int i=s.indexStart;i<s.indexStart+s.indexCount;i++) {
                    uint idx=mesh.indexFormat==IndexFormat.UInt32 ? BitConverter.ToUInt32(bytes,i*4) : BitConverter.ToUInt16(bytes,i*2);
                    Require(idx+s.baseVertex<mesh.vertexCount,"GPU index points outside mesh.");
                }
            }
        } else {
            int stride=mesh.GetVertexBufferStride(stream);
            Require(bytes.Length>=stride*mesh.vertexCount,"Truncated GPU data.");
            foreach(var a in mesh.GetVertexAttributes().Where(v=>v.stream==stream)) {
                if(a.format!=VertexAttributeFormat.Float32) continue;
                int offset=mesh.GetVertexAttributeOffset(a.attribute);
                float min=float.MaxValue,max=float.MinValue;
                for(int v=0;v<mesh.vertexCount;v++)
                for(int k=0;k<a.dimension;k++) {
                    float x=BitConverter.ToSingle(bytes,v*stride+offset+4*k);
                    Require(!float.IsNaN(x)&&!float.IsInfinity(x),"Nonfinite GPU vertex data.");
                    min=Math.Min(min,x); max=Math.Max(max,x);
                }
                Debug.Log($"STREAM_VALUES {mesh.name} {a.attribute} min={min:R} max={max:R}");
            }
        }
    }
}
