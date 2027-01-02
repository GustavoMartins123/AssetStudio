#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed partial class SceneRendererVulkanMdiAndTranslatorTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<(bool Available, string? Reason)> VulkanAvailability = new(static () =>
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware: GraphicsTestProfile.Software);
        return (available, reason);
    });

    private static void EnsureVulkanAvailable()
    {
        var (available, reason) = VulkanAvailability.Value;
        Assert.True(available, reason);
    }

    // -------------------------------------------------------------------------
    // Precompiled SM5.0 DXBC test payloads (cross-platform, zero D3DCompile dependency)
    // -------------------------------------------------------------------------

    // VS (non-instanced): UnityPerDraw(b0), UnityPerFrame(b1), UnityPerMaterial(b2), POSITION+NORMAL -> SV_POSITION+COLOR0
    private static readonly byte[] NonInstVsDxbc = Convert.FromBase64String("RFhCQ8KE2jaZQALuzw596O6UDvcBAAAAzAYAAAUAAAA0AAAAtAIAAAQDAABYAwAAMAYAAFJERUZ4AgAAAwAAAMgAAAADAAAAPAAAAAAF/v8AgQAAUAIAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAnAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAACpAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAAQAAALcAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAAEAAAABAAAAVW5pdHlQZXJEcmF3AFVuaXR5UGVyRnJhbWUAVW5pdHlQZXJNYXRlcmlhbACcAAAAAgAAABABAACAAAAAAAAAAAAAAACpAAAAAQAAALgBAABAAAAAAAAAAAAAAAC3AAAAAQAAAPABAAAQAAAAAAAAAAAAAABgAQAAAAAAAEAAAAACAAAAgAEAAAAAAAD/////AAAAAP////8AAAAApAEAAEAAAABAAAAAAgAAAIABAAAAAAAA/////wAAAAD/////AAAAAHVuaXR5X09iamVjdFRvV29ybGQAZmxvYXQ0eDQAq6urAwADAAQABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB0AQAAdW5pdHlfV29ybGRUb09iamVjdADgAQAAAAAAAEAAAAACAAAAgAEAAAAAAAD/////AAAAAP////8AAAAAdW5pdHlfTWF0cml4VlAAqxgCAAAAAAAAEAAAAAIAAAAsAgAAAAAAAP////8AAAAA/////wAAAABfQmFzZUNvbG9yAGZsb2F0NACrqwEAAwABAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIwIAAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQBJU0dOSAAAAAIAAAAIAAAAOAAAAAAAAAAAAAAAAwAAAAAAAAAPBwAAQQAAAAAAAAAAAAAAAwAAAAEAAAAHBwAAUE9TSVRJT04ATk9STUFMAE9TR05MAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAADAAAAAAAAAA8AAABEAAAAAAAAAAAAAAADAAAAAQAAAA8AAABTVl9QT1NJVElPTgBDT0xPUgCrq1NIRVjQAgAAUAABALQAAABqCAABWQAABEaOIAAAAAAABwAAAFkAAARGjiAAAQAAAAQAAABZAAAERo4gAAIAAAABAAAAXwAAA3IQEAAAAAAAXwAAA3IQEAABAAAAZwAABPIgEAAAAAAAAQAAAGUAAAPyIBAAAQAAAGgAAAICAAAAOAAACPIAEAAAAAAAVhUQAAAAAABGjiAAAAAAAAEAAAAyAAAK8gAQAAAAAABGjiAAAAAAAAAAAAAGEBAAAAAAAEYOEAAAAAAAMgAACvIAEAAAAAAARo4gAAAAAAACAAAAphoQAAAAAABGDhAAAAAAAAAAAAjyABAAAAAAAEYOEAAAAAAARo4gAAAAAAADAAAAOAAACPIAEAABAAAAVgUQAAAAAABGjiAAAQAAAAEAAAAyAAAK8gAQAAEAAABGjiAAAQAAAAAAAAAGABAAAAAAAEYOEAABAAAAMgAACvIAEAABAAAARo4gAAEAAAACAAAApgoQAAAAAABGDhAAAQAAADIAAAryIBAAAAAAAEaOIAABAAAAAwAAAPYPEAAAAAAARg4QAAEAAAAQAAAIEgAQAAAAAABGEhAAAQAAAEaCIAAAAAAABAAAABAAAAgiABAAAAAAAEYSEAABAAAARoIgAAAAAAAFAAAAEAAACEIAEAAAAAAARhIQAAEAAABGgiAAAAAAAAYAAAAQAAAHggAQAAAAAABGAhAAAAAAAEYCEAAAAAAARAAABYIAEAAAAAAAOgAQAAAAAAA4AAAHcgAQAAAAAAD2DxAAAAAAAEYCEAAAAAAAECAAChIAEAAAAAAAhgEQAAAAAAACQAAALJXNPiyVzT7nuFI/AAAAADIAAAkSABAAAAAAAAoAEAAAAAAAAUAAAGZmJj8BQAAAMzOzPjgAAAhyIBAAAQAAAAYAEAAAAAAARoIgAAIAAAAAAAAANgAABYIgEAABAAAAAUAAAAAAgD8+AAABU1RBVJQAAAATAAAAAgAAAAAAAAAEAAAAEQAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

    // VS (INSTANCING_ON): UnityInstancing_PerDraw0(b0, 128 instances), UnityPerFrame(b1), UnityPerMaterial(b2), SV_InstanceID
    private static readonly byte[] InstVsDxbc = Convert.FromBase64String("RFhCQxxkhWg87n8SW5t6oKMf7H4BAAAAuAcAAAUAAAA0AAAAGAMAAJADAADkAwAAHAcAAFJERUbcAgAAAwAAANQAAAADAAAAPAAAAAAF/v8AgQAAtAIAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAnAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAAC1AAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAAQAAAMMAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAAEAAAABAAAAVW5pdHlJbnN0YW5jaW5nX1BlckRyYXcwAFVuaXR5UGVyRnJhbWUAVW5pdHlQZXJNYXRlcmlhbACcAAAAAQAAABwBAAAAQAAAAAAAAAAAAAC1AAAAAQAAAPgBAABAAAAAAAAAAAAAAADDAAAAAQAAAFQCAAAQAAAAAAAAAAAAAABEAQAAAAAAAABAAAACAAAA1AEAAAAAAAD/////AAAAAP////8AAAAAdW5pdHlfQnVpbHRpbnMwQXJyYXkAUGVyRHJhd0luc3QAdW5pdHlfT2JqZWN0VG9Xb3JsZABmbG9hdDR4NACrqwMAAwAEAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeQEAAHVuaXR5X1dvcmxkVG9PYmplY3QAZQEAAIQBAAAAAAAAqAEAAIQBAABAAAAABQAAAAEAIACAAAIAvAEAAAAAAAAAAAAAAAAAAAAAAABZAQAAIAIAAAAAAABAAAAAAgAAADACAAAAAAAA/////wAAAAD/////AAAAAHVuaXR5X01hdHJpeFZQAKsDAAMABAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHkBAAB8AgAAAAAAABAAAAACAAAAkAIAAAAAAAD/////AAAAAP////8AAAAAX0Jhc2VDb2xvcgBmbG9hdDQAq6sBAAMAAQAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIcCAABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEASVNHTnAAAAADAAAACAAAAFAAAAAAAAAAAAAAAAMAAAAAAAAADwcAAFkAAAAAAAAAAAAAAAMAAAABAAAABwcAAGAAAAAAAAAACAAAAAEAAAACAAAAAQEAAFBPU0lUSU9OAE5PUk1BTABTVl9JbnN0YW5jZUlEAKurT1NHTkwAAAACAAAACAAAADgAAAAAAAAAAQAAAAMAAAAAAAAADwAAAEQAAAAAAAAAAAAAAAMAAAABAAAADwAAAFNWX1BPU0lUSU9OAENPTE9SAKurU0hFWDADAABQAAEAzAAAAGoIAAFZCAAERo4gAAAAAAD/AwAAWQAABEaOIAABAAAABAAAAFkAAARGjiAAAgAAAAEAAABfAAADchAQAAAAAABfAAADchAQAAEAAABgAAAEEhAQAAIAAAAIAAAAZwAABPIgEAAAAAAAAQAAAGUAAAPyIBAAAQAAAGgAAAIDAAAAKQAABxIAEAAAAAAAChAQAAIAAAABQAAAAwAAADgAAAryABAAAQAAAFYVEAAAAAAARo4gBgAAAAABAAAACgAQAAAAAAAyAAAL8gAQAAEAAABGjiAEAAAAAAoAEAAAAAAABhAQAAAAAABGDhAAAQAAADIAAAzyABAAAQAAAEaOIAYAAAAAAgAAAAoAEAAAAAAAphoQAAAAAABGDhAAAQAAAAAAAAryABAAAQAAAEYOEAABAAAARo4gBgAAAAADAAAACgAQAAAAAAA4AAAI8gAQAAIAAABWBRAAAQAAAEaOIAABAAAAAQAAADIAAAryABAAAgAAAEaOIAABAAAAAAAAAAYAEAABAAAARg4QAAIAAAAyAAAK8gAQAAIAAABGjiAAAQAAAAIAAACmChAAAQAAAEYOEAACAAAAMgAACvIgEAAAAAAARo4gAAEAAAADAAAA9g8QAAEAAABGDhAAAgAAABAAAAoSABAAAQAAAEYSEAABAAAARoIgBgAAAAAEAAAACgAQAAAAAAAQAAAKIgAQAAEAAABGEhAAAQAAAEaCIAYAAAAABQAAAAoAEAAAAAAAEAAACkIAEAABAAAARhIQAAEAAABGgiAGAAAAAAYAAAAKABAAAAAAABAAAAcSABAAAAAAAEYCEAABAAAARgIQAAEAAABEAAAFEgAQAAAAAAAKABAAAAAAADgAAAdyABAAAAAAAAYAEAAAAAAARgIQAAEAAAAQIAAKEgAQAAAAAACGARAAAAAAAAJAAAAslc0+LJXNPue4Uj8AAAAAMgAACRIAEAAAAAAACgAQAAAAAAABQAAAZmYmPwFAAAAzM7M+OAAACHIgEAABAAAABgAQAAAAAABGgiAAAgAAAAAAAAA2AAAFgiAQAAEAAAABQAAAAACAPz4AAAFTVEFUlAAAABQAAAADAAAAAAAAAAUAAAARAAAAAQAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    // PS: passes COLOR0 to SV_TARGET
    private static readonly byte[] InstPsDxbc = Convert.FromBase64String("RFhCQ55UwuiJyiwaoYPpdh52I54BAAAACAIAAAUAAAA0AAAAoAAAAPQAAAAoAQAAbAEAAFJERUZkAAAAAAAAAAAAAAAAAAAAPAAAAAAF//8AgQAAPAAAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAATWljcm9zb2Z0IChSKSBITFNMIFNoYWRlciBDb21waWxlciAxMC4xAElTR05MAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAADAAAAAAAAAA8AAABEAAAAAAAAAAAAAAADAAAAAQAAAA8PAABTVl9QT1NJVElPTgBDT0xPUgCrq09TR04sAAAAAQAAAAgAAAAgAAAAAAAAAAAAAAADAAAAAAAAAA8AAABTVl9UQVJHRVQAq6tTSEVYPAAAAFAAAAAPAAAAaggAAWIQAAPyEBAAAQAAAGUAAAPyIBAAAAAAADYAAAXyIBAAAAAAAEYeEAABAAAAPgAAAVNUQVSUAAAAAgAAAAAAAAAAAAAAAgAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==");

    // CS: RWBuffer<uint> u0 + StructuredBuffer<uint> t0 (dcl_uav_typed_buffer, bufinfo, ld_uav_typed, imm_atomic_iadd, store_uav_typed)
    private static readonly byte[] RwBufferCsDxbc = Convert.FromBase64String("RFhCQ0UTjlgirkjH2szCGeyyce8BAAAAZAMAAAUAAAA0AAAAXAEAAGwBAAB8AQAAyAIAAFJERUYgAQAAAQAAAIQAAAACAAAAPAAAAAAFU0MAgQAA+AAAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAfAAAAAUAAAAGAAAAAQAAAAQAAAAAAAAAAQAAAAEAAAB/AAAABAAAAAQAAAABAAAA/////wAAAAABAAAAAQAAAHQwAHUwAKurfAAAAAEAAACcAAAABAAAAAAAAAADAAAAxAAAAAAAAAAEAAAAAgAAANQAAAAAAAAA/////wAAAAD/////AAAAACRFbGVtZW50AGR3b3JkAKsAABMAAQABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAM0AAABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEASVNHTggAAAAAAAAACAAAAE9TR04IAAAAAAAAAAgAAABTSEVYRAEAAFAABQBRAAAAaggAAaIAAAQAcBAAAAAAAAQAAACcCAAEAOARAAAAAABERAAAXwAAAhIAAgBoAAACAQAAAJsAAAQBAAAAAQAAAAEAAACjAACIQgAAgAMREQASABAAAAAAAAYAAgBG7hEAAAAAAHkAAIdCAACAAxERACIAEAAAAAAAFu4RAAAAAAAeAAAHEgAQAAAAAAAaABAAAAAAAAoAEAAAAAAApwAAiwIjAICDmRkAIgAQAAAAAAABQAAAAAAAAAFAAAAAAAAABnAQAAAAAAAeAAAHEgAQAAAAAAAaABAAAAAAAAoAEAAAAAAAtAAACBIAEAAAAAAAAOARAAAAAAAKAAIACgAQAAAAAAAeAAAGIgAQAAAAAAAKAAIAAUAAAAEAAACkAAAH8uARAAAAAABWBRAAAAAAAAYAEAAAAAAAPgAAAVNUQVSUAAAACQAAAAEAAAAAAAAAAQAAAAAAAAADAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAQAAAA==");

    // CS: RWTexture2D<uint> u0 + Buffer<float4> t0 (resinfo on UAV texture & SRV buffer, imm_atomic_iadd on typed image, store_uav_typed)
    private static readonly byte[] TypedImgAtomicResInfoCsDxbc = Convert.FromBase64String("RFhCQ8ZwcEVnyIvqvS25z40R7IcBAAAA1AIAAAUAAAA0AAAA6AAAAPgAAAAIAQAAOAIAAFJERUasAAAAAAAAAAAAAAACAAAAPAAAAAAFU0MAgQAAggAAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAfAAAAAIAAAAFAAAAAQAAAP////8AAAAAAQAAAA0AAAB/AAAABAAAAAQAAAAEAAAA/////wAAAAABAAAAAQAAAHQwAHUwAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQCrq0lTR04IAAAAAAAAAAgAAABPU0dOCAAAAAAAAAAIAAAAU0hFWCgBAABQAAUASgAAAGoIAAFYCAAEAHAQAAAAAABVVQAAnBgABADgEQAAAAAAREQAAF8AAAIyAAIAaAAAAgIAAACbAAAEAQAAAAEAAAABAAAAPRAAicIAAIADEREAMgAQAAAAAAABQAAAAAAAAEbuEQAAAAAAHgAABxIAEAAAAAAAGgAQAAAAAAAKABAAAAAAAHkAAIdCAACAQ1UVACIAEAAAAAAAFn4QAAAAAAAeAAAHEgAQAAAAAAAaABAAAAAAAAoAEAAAAAAAtAAACBIAEAAAAAAAAOARAAAAAABGAAIACgAQAAAAAAAeAAAJ8gAQAAEAAABGBQIAAkAAAAEAAAAAAAAAAAAAAAAAAACkAAAH8uARAAAAAABGDhAAAQAAAAYAEAAAAAAAPgAAAVNUQVSUAAAACAAAAAIAAAAAAAAAAQAAAAAAAAADAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAQAAAA==");

    // CS: AppendStructuredBuffer<uint> u0 + ConsumeStructuredBuffer<uint> u1 (imm_atomic_alloc, imm_atomic_consume)
    private static readonly byte[] AppendConsumeCsDxbc = Convert.FromBase64String("RFhCQxZ76NU6jWVE0g6cT88AtVQBAAAASAMAAAUAAAA0AAAApAEAALQBAADEAQAArAIAAFJERUZoAQAAAgAAAIwAAAACAAAAPAAAAAAFU0MAgQAAQAEAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAfAAAAAkAAAAGAAAAAQAAAAQAAAAAAAAAAQAAAAEAAACDAAAACgAAAAYAAAABAAAABAAAAAEAAAABAAAAAQAAAG91dEJ1ZgBpbkJ1ZgCrq6t8AAAAAQAAALwAAAAEAAAAAAAAAAMAAACDAAAAAQAAABgBAAAEAAAAAAAAAAMAAADkAAAAAAAAAAQAAAACAAAA9AAAAAAAAAD/////AAAAAP////8AAAAAJEVsZW1lbnQAZHdvcmQAqwAAEwABAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA7QAAAOQAAAAAAAAABAAAAAIAAAD0AAAAAAAAAP////8AAAAA/////wAAAABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEASVNHTggAAAAAAAAACAAAAE9TR04IAAAAAAAAAAgAAABTSEVY4AAAAFAABQA4AAAAaggAAZ4AAAQA4BEAAAAAAAQAAACeAAAEAOARAAEAAAAEAAAAXwAAAhIAAgBoAAACAgAAAJsAAAQBAAAAAQAAAAEAAACzAAAFEgAQAAAAAAAA4BEAAQAAALIAAAUSABAAAQAAAADgEQAAAAAApwAAiwIjAICDmRkAEgAQAAAAAAAKABAAAAAAAAFAAAAAAAAABuARAAEAAAAeAAAGEgAQAAAAAAAKABAAAAAAAAoAAgCoAAAJEuARAAAAAAAKABAAAQAAAAFAAAAAAAAACgAQAAAAAAA+AAABU1RBVJQAAAAGAAAAAgAAAAAAAAABAAAAAAAAAAEAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAAAABAAAA");

    // PS: sampleinfo, samplepos (rasterizer + Texture2DMS), eval_centroid, eval_sample_index, eval_snapped
    private static readonly byte[] SampleInfoPosEvalPsDxbc = Convert.FromBase64String("RFhCQw61Oh9L/VoTKnrZFFburTkBAAAARAMAAAUAAAA0AAAAxAAAABwBAABQAQAAqAIAAFJERUaIAAAAAAAAAAAAAAABAAAAPAAAAAAF//8AgQAAXwAAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAXAAAAAIAAAAFAAAABgAAAAQAAAAAAAAAAQAAAA0AAAB0MABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEAq0lTR05QAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAADAAAAAAAAAA8AAABEAAAAAAAAAAAAAAADAAAAAQAAAA8PAABTVl9QT1NJVElPTgBURVhDT09SRACrq6tPU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAAAAAAAAwAAAAAAAAAPAAAAU1ZfVEFSR0VUAKurU0hFWFABAABQAAAAVAAAAGoIAAFYIAQEAHAQAAAAAABVVQAAYhAAA/IQEAABAAAAZQAAA/IgEAAAAAAAaAAAAgIAAADNAAAF8gAQAAAAAABGHhAAAQAAAMwAAAfyABAAAQAAAEYeEAABAAAAAUAAAAAAAAAAAAAH8gAQAAAAAABGDhAAAAAAAEYOEAABAAAAywAACvIAEAABAAAARh4QAAEAAAACQAAAAQAAAP////8AAAAAAAAAAAAAAAfyABAAAAAAAEYOEAAAAAAARg4QAAEAAABuAAAGMgAQAAEAAABG4AAAAUAAAAAAAABuAAAIwgAQAAEAAAAGdBAAAAAAAAFAAAABAAAAAAAAAAAAAAfyABAAAAAAAEYOEAAAAAAARg4QAAEAAABvAAAEEgAQAAEAAAAK4AAAAAAAB/IgEAAAAAAARg4QAAAAAAAGABAAAQAAAD4AAAFTVEFUlAAAAAsAAAACAAAAAAAAAAIAAAAEAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    // VS: emits SV_RenderTargetArrayIndex and SV_ViewportArrayIndex from SV_InstanceID
    private static readonly byte[] VsLayerViewportDxbc = Convert.FromBase64String("RFhCQwT97IzW77MxRTEfk7g74TkBAAAA5AIAAAYAAAA4AAAApAAAAPwAAACQAQAAOAIAAEgCAABSREVGZAAAAAAAAAAAAAAAAAAAADwAAAAABf7/AIEAADwAAABSRDExPAAAABgAAAAgAAAAKAAAACQAAAAMAAAAAAAAAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQBJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAAAAAAAAwAAAAAAAAAPDwAAQQAAAAAAAAAIAAAAAQAAAAEAAAABAQAAUE9TSVRJT04AU1ZfSW5zdGFuY2VJRACrT1NHTowAAAADAAAACAAAAFAAAAAAAAAAAQAAAAMAAAAAAAAADwAAAFwAAAAAAAAABAAAAAEAAAABAAAAAQ4AAHYAAAAAAAAABQAAAAEAAAABAAAAAg0AAFNWX1BPU0lUSU9OAFNWX1JlbmRlclRhcmdldEFycmF5SW5kZXgAU1ZfVmlld3BvcnRBcnJheUluZGV4AFNIRVigAAAAUAABACgAAABqCAABXwAAA/IQEAAAAAAAYAAABBIQEAABAAAACAAAAGcAAATyIBAAAAAAAAEAAABnAAAEEiAQAAEAAAAEAAAAZwAABCIgEAABAAAABQAAADYAAAXyIBAAAAAAAEYeEAAAAAAANgAABRIgEAABAAAAChAQAAEAAAABAAAHIiAQAAEAAAAKEBAAAQAAAAFAAAABAAAAPgAAAVNGSTAIAAAAACAAAAAAAABTVEFUlAAAAAQAAAAAAAAAAAAAAAUAAAAAAAAAAAAAAAEAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    // GS: triangle -> TriangleStream passthrough
    private static readonly byte[] GsTriangleDxbc = Convert.FromBase64String("RFhCQ0rwASeNS6OsTOk98Gn4VCgBAAAAeAIAAAUAAAA0AAAAoAAAANQAAAAMAQAA3AEAAFJERUZkAAAAAAAAAAAAAAAAAAAAPAAAAAAFU0cAgQAAPAAAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAATWljcm9zb2Z0IChSKSBITFNMIFNoYWRlciBDb21waWxlciAxMC4xAElTR04sAAAAAQAAAAgAAAAgAAAAAAAAAAEAAAADAAAAAAAAAA8PAABTVl9QT1NJVElPTgBPU0c1MAAAAAEAAAAIAAAAAAAAACQAAAAAAAAAAQAAAAMAAAAAAAAADwAAAFNWX1BPU0lUSU9OAFNIRVjIAAAAUAACADIAAABqCAABYQAABfIQIAADAAAAAAAAAAEAAABdGAABjwAAAwAAEQAAAAAAXCgAAWcAAATyIBAAAAAAAAEAAABeAAACAwAAADYAAAbyIBAAAAAAAEYeIAAAAAAAAAAAAHUAAAMAABEAAAAAADYAAAbyIBAAAAAAAEYeIAABAAAAAAAAAHUAAAMAABEAAAAAADYAAAbyIBAAAAAAAEYeIAACAAAAAAAAAHUAAAMAABEAAAAAAHYAAAMAABEAAAAAAD4AAAFTVEFUlAAAAAgAAAAAAAAAAAAAAAIAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAwAAAAUAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    // HS: triangle domain hull shader
    private static readonly byte[] HsTriangleDxbc = Convert.FromBase64String("RFhCQ5t0qYtFQUJqN4+qxBpgn4cBAAAAHAMAAAYAAAA4AAAApAAAANgAAAAMAQAAoAEAAIACAABSREVGZAAAAAAAAAAAAAAAAAAAADwAAAAABVNIAIEAADwAAABSRDExPAAAABgAAAAgAAAAKAAAACQAAAAMAAAAAAAAAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQBJU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAABAAAAAwAAAAAAAAAPDwAAU1ZfUE9TSVRJT04AT1NHTiwAAAABAAAACAAAACAAAAAAAAAAAQAAAAMAAAAAAAAADwAAAFNWX1BPU0lUSU9OAFBDU0eMAAAABAAAAAgAAABoAAAAAAAAAA0AAAADAAAAAAAAAAEOAABoAAAAAQAAAA0AAAADAAAAAQAAAAEOAABoAAAAAgAAAA0AAAADAAAAAgAAAAEOAAB2AAAAAAAAAA4AAAADAAAAAwAAAAEOAABTVl9UZXNzRmFjdG9yAFNWX0luc2lkZVRlc3NGYWN0b3IAq6tTSEVY2AAAAFAAAwA2AAAAcQAAAZMYAAGUGAABlRAAAZYIAAGXGAABaggAAXMAAAGZAAACAwAAAF8AAAIAcAEAZwAABBIgEAAAAAAAEQAAAGcAAAQSIBAAAQAAABIAAABnAAAEEiAQAAIAAAATAAAAaAAAAgEAAABbAAAEEiAQAAAAAAADAAAANgAABBIAEAAAAAAACnABADYAAAYSIJAACgAQAAAAAAABQAAAAAAAQD4AAAFzAAABZwAABBIgEAADAAAAFAAAADYAAAUSIBAAAwAAAAFAAAAAAABAPgAAAVNUQVSUAAAABQAAAAEAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAMAAAAAAAAAAAAAAAAAAAAKAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAwAAAAMAAAABAAAAAgAAAAAAAAAAAAAAAAAAAA==");

    // DS: triangle domain evaluation shader
    private static readonly byte[] DsTriangleDxbc = Convert.FromBase64String("RFhCQ1Lb1RkRYeSV6b/yWgCod/4BAAAA8AIAAAYAAAA4AAAApAAAANgAAABsAQAAoAEAAFQCAABSREVGZAAAAAAAAAAAAAAAAAAAADwAAAAABVNEAIEAADwAAABSRDExPAAAABgAAAAgAAAAKAAAACQAAAAMAAAAAAAAAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQBJU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAABAAAAAwAAAAAAAAAPDwAAU1ZfUE9TSVRJT04AUENTR4wAAAAEAAAACAAAAGgAAAAAAAAADQAAAAMAAAAAAAAAAQAAAGgAAAABAAAADQAAAAMAAAABAAAAAQAAAGgAAAACAAAADQAAAAMAAAACAAAAAQAAAHYAAAAAAAAADgAAAAMAAAADAAAAAQAAAFNWX1Rlc3NGYWN0b3IAU1ZfSW5zaWRlVGVzc0ZhY3RvcgCrq09TR04sAAAAAQAAAAgAAAAgAAAAAAAAAAEAAAADAAAAAAAAAA8AAABTVl9QT1NJVElPTgBTSEVYrAAAAFAABAArAAAAkxgAAZUQAAFqCAABXwAAAnLAAQBfAAAE8pAhAAMAAAAAAAAAZwAABPIgEAAAAAAAAQAAAGgAAAIBAAAAOAAAB/IAEAAAAAAAVsUBAEaeIQABAAAAAAAAADIAAAnyABAAAAAAAEaeIQAAAAAAAAAAAAbAAQBGDhAAAAAAADIAAAnyIBAAAAAAAEaeIQACAAAAAAAAAKbKAQBGDhAAAAAAAD4AAAFTVEFUlAAAAAQAAAABAAAAAAAAAAMAAAADAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAMAAAAAAAAAAAAAAAIAAAAAAAAAAAAAAAAAAAA=");

    // -------------------------------------------------------------------------
    // Part A: SceneRenderer Vulkan Bindless + MDI + GPU Occlusion Culling Parity
    // -------------------------------------------------------------------------

    [Fact]
    public void SceneRenderer_VulkanBindlessAndMdi_MatchesFallbackAndD3D11_WithReducedDrawsAndDescriptors()
    {
        EnsureVulkanAvailable();

        const int width = 160;
        const int height = 120;
        const int matCount = 16;
        const int submeshCount = 8;
        const int drawCount = 96;

        var scene = BuildMultiMaterialFallbackScene(width, height, matCount, submeshCount, drawCount);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            ReuseReadbackBuffer = true,
            EnableGpuOcclusionCulling = false
        };

        byte[] fbPixels;
        VulkanDeviceStats fbStats;
        int fbSrDraws;
        using (var vkFb = new VulkanPreviewDevice(new VulkanContextOptions(
            ForceSoftware: GraphicsTestProfile.Software,
            DisableMultiDrawIndirect: true,
            DisableDrawIndirectCount: true,
            DisableBindlessTextures: true)))
        using (var srFb = new ShaderPreviewRenderer.SceneRenderer(vkFb))
        {
            scene.Upload(srFb);
            for (int w = 0; w < 2; w++)
                srFb.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            vkFb.ResetStats();
            var frame = srFb.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            fbPixels = frame.RgbaPixels.ToArray();
            fbStats = vkFb.Stats;
            fbSrDraws = srFb.LastFrameDrawCallCount;
            Assert.Equal(0, srFb.LastFrameMdiCallCount);
            Assert.False(srFb.LastFrameBindlessActive);
            Assert.Equal(0L, fbStats.MultiDrawIndirectCalls);
        }

        byte[] defPixels;
        VulkanDeviceStats defStats;
        using (var vkDef = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software)))
        using (var srDef = new ShaderPreviewRenderer.SceneRenderer(vkDef))
        {
            scene.Upload(srDef);
            for (int w = 0; w < 2; w++)
                srDef.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            vkDef.ResetStats();
            var frame = srDef.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            defPixels = frame.RgbaPixels.ToArray();
            defStats = vkDef.Stats;

            _output.WriteLine($"Fallback draws={fbStats.DrawCalls} dsAlloc={fbStats.DescriptorSetsAllocated} | Default draws={defStats.DrawCalls} mdi={defStats.MultiDrawIndirectCalls} dsAlloc={defStats.DescriptorSetsAllocated} dsReuse={defStats.DescriptorSetsReused}");

            if (vkDef.Capabilities.SupportsMultiDrawIndirect && vkDef.ContextCapabilities.DrawIndirectFirstInstance)
            {
                Assert.True(srDef.LastFrameMdiCallCount > 0, "Expected Vulkan MDI calls to be active.");
                Assert.Equal(drawCount, srDef.LastFrameMdiDrawCount);
                Assert.True(defStats.MultiDrawIndirectCalls > 0);
                Assert.True(defStats.DrawCalls < fbStats.DrawCalls, $"Expected MDI draws ({defStats.DrawCalls}) < fallback ({fbStats.DrawCalls}).");
                Assert.True(defStats.DescriptorSetsAllocated < fbStats.DescriptorSetsAllocated,
                    $"Expected MDI dsAlloc ({defStats.DescriptorSetsAllocated}) < fallback ({fbStats.DescriptorSetsAllocated}).");
                Assert.True(srDef.LastFrameDrawCallCount < fbSrDraws);

                if (vkDef.Capabilities.SupportsBindlessTextures)
                {
                    Assert.True(srDef.LastFrameBindlessActive, "Expected Vulkan bindless textures to be active.");
                    Assert.Equal(1, srDef.LastFrameMdiCallCount);
                    Assert.Equal(0L, defStats.BindlessDescriptorUpdates);
                    Assert.True(defStats.DescriptorSetsReused > 0, "Expected persistent bindless descriptor set reuse in steady state.");
                }
            }
            Assert.Equal(0L, defStats.PipelinesCreatedDuringDraw);
            Assert.Equal(0L, defStats.ShaderTranslations);
            Assert.Equal(1L, defStats.Submissions);
        }

        var (maeFb, maxFb) = ComparePixels(defPixels, fbPixels);
        Assert.Equal(0, maxFb);
        Assert.Equal(0.0, maeFb);

        // Verify MDI-only mode (bindless disabled, MDI enabled) matches fallback bit-for-bit.
        using (var vkMdi = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableBindlessTextures: true)))
        using (var srMdi = new ShaderPreviewRenderer.SceneRenderer(vkMdi))
        {
            scene.Upload(srMdi);
            for (int w = 0; w < 2; w++)
                srMdi.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            vkMdi.ResetStats();
            var frame = srMdi.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            var (maeMdi, maxMdi) = ComparePixels(frame.RgbaPixels.ToArray(), fbPixels);
            Assert.Equal(0, maxMdi);
            Assert.Equal(0.0, maeMdi);
            Assert.False(srMdi.LastFrameBindlessActive);
            if (vkMdi.Capabilities.SupportsMultiDrawIndirect && vkMdi.ContextCapabilities.DrawIndirectFirstInstance)
            {
                Assert.True(srMdi.LastFrameMdiCallCount > 0);
                Assert.Equal(0L, vkMdi.Stats.PipelinesCreatedDuringDraw);
                Assert.Equal(0L, vkMdi.Stats.ShaderTranslations);
            }
        }

        // Verify native Windows Direct3D 11 preservation & visual parity.
        if (OperatingSystem.IsWindows())
        {
            using var d3d = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
            using var srD3d = new ShaderPreviewRenderer.SceneRenderer(d3d);
            scene.Upload(srD3d);
            var d3dFrame = srD3d.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            Assert.Equal(0, srD3d.LastFrameMdiCallCount);
            Assert.False(srD3d.LastFrameBindlessActive);
            var (maeD3d, maxD3d) = ComparePixels(defPixels, d3dFrame.RgbaPixels.ToArray());
            _output.WriteLine($"Vulkan vs D3D11: MAE={maeD3d:F4}, maxDiff={maxD3d}");
            Assert.True(maeD3d <= 1.0, $"Expected Vulkan vs D3D11 MAE <= 1.0, got {maeD3d:F4}");
            Assert.True(maxD3d <= 16, $"Expected Vulkan vs D3D11 maxDiff <= 16, got {maxD3d}");
        }
    }

    [Fact]
    public void SceneRenderer_VulkanCapabilityGatingMatrix_DegradesGracefullyWithExactParity()
    {
        EnsureVulkanAvailable();

        const int width = 128;
        const int height = 96;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 8, submeshCount: 4, drawCount: 32);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };

        byte[] referencePixels;
        using (var vkRef = new VulkanPreviewDevice(new VulkanContextOptions(
            ForceSoftware: GraphicsTestProfile.Software,
            DisableMultiDrawIndirect: true,
            DisableDrawIndirectCount: true,
            DisableBindlessTextures: true)))
        using (var srRef = new ShaderPreviewRenderer.SceneRenderer(vkRef))
        {
            scene.Upload(srRef);
            var frame = srRef.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            referencePixels = frame.RgbaPixels.ToArray();
        }

        var configs = new (string Name, VulkanContextOptions Options, bool ExpectMdiDisabled)[]
        {
            ("NoPartiallyBound", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisablePartiallyBoundDescriptors: true), false),
            ("NoUpdateAfterBind", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableUpdateAfterBindDescriptors: true), false),
            ("NoFirstInstance", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableDrawIndirectFirstInstance: true), true),
            ("NoIndirectCount", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableDrawIndirectCount: true), false),
            ("NoMdi", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableMultiDrawIndirect: true), true),
            ("NoBindless", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableBindlessTextures: true), false),
        };

        foreach (var (name, vkOpts, expectMdiDisabled) in configs)
        {
            using var vk = new VulkanPreviewDevice(vkOpts);
            using var sr = new ShaderPreviewRenderer.SceneRenderer(vk);
            scene.Upload(sr);
            var frame = sr.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            var (mae, maxDiff) = ComparePixels(frame.RgbaPixels.ToArray(), referencePixels);
            _output.WriteLine($"Gating [{name}]: mdiCalls={sr.LastFrameMdiCallCount}, bindless={sr.LastFrameBindlessActive}, mae={mae:F4}, maxDiff={maxDiff}");
            Assert.Equal(0, maxDiff);
            Assert.Equal(0.0, mae);
            if (expectMdiDisabled)
            {
                Assert.Equal(0, sr.LastFrameMdiCallCount);
            }
        }
    }

    [Fact]
    public void SceneRenderer_VulkanGpuOcclusionCulling_MdiCountAndNoCountModes_MatchNonCulledAndRescueDisocclusion()
    {
        EnsureVulkanAvailable();

        const int width = 160;
        const int height = 120;
        var scene = BuildFrontOccluderDisocclusionScene(width, height);

        var noCullOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };
        var cullOpts = noCullOpts with { EnableGpuOcclusionCulling = true };

        var drawsNoWall = scene.Draws.Where(d => d.ItemIndex != 0).ToArray();
        Assert.Equal(scene.Draws.Length - 1, drawsNoWall.Length);
        var frameCameras = new[] { scene.Cameras[0], scene.Cameras[1], scene.Cameras[2], scene.Cameras[0], scene.Cameras[0] };
        var frameDraws = new[] { scene.Draws, scene.Draws, scene.Draws, scene.Draws, drawsNoWall };
        int frameCount = frameCameras.Length;

        // Render 5-frame sequence:
        // 0: occluded (no Hi-Z history)
        // 1: identical static occluded frame (exact Hi-Z match skips redundant rescue)
        // 2: camera shifts aside uncovering behind-wall geometry (camera disocclusion rescue)
        // 3: camera returns occluded
        // 4: static camera with occluder wall removed (draw-list change forces disocclusion rescue)
        byte[][] refFrames = new byte[frameCount][];
        using (var vkRef = new VulkanPreviewDevice(new VulkanContextOptions(
            ForceSoftware: GraphicsTestProfile.Software, DisableMultiDrawIndirect: true, DisableDrawIndirectCount: true, DisableBindlessTextures: true)))
        using (var srRef = new ShaderPreviewRenderer.SceneRenderer(vkRef))
        {
            scene.Upload(srRef);
            for (int f = 0; f < frameCount; f++)
            {
                var (v, p, e) = frameCameras[f];
                refFrames[f] = srRef.Render(frameDraws[f], v, p, e, width, height, 0f, CancellationToken.None, noCullOpts, null, scene.Near, scene.Far).RgbaPixels.ToArray();
            }
        }

        // Confirm camera move on Frame 2 and wall removal on Frame 4 actually reveal behind-wall geometry.
        var (camMoveMae, _) = ComparePixels(refFrames[2], refFrames[1]);
        Assert.True(camMoveMae > 2.0, $"Expected camera shift to uncover hidden geometry, got MAE={camMoveMae:F2}");
        var (wallRemovedMae, _) = ComparePixels(refFrames[4], refFrames[3]);
        Assert.True(wallRemovedMae > 2.0, $"Expected removing front occluder on static camera to uncover hidden geometry, got MAE={wallRemovedMae:F2}");

        var modes = new (string Name, VulkanContextOptions Options, bool ExpectCount, bool ExpectMdi)[]
        {
            ("Vulkan_Default_MdiCount", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software), true, true),
            ("Vulkan_MdiNoIndirectCount", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableDrawIndirectCount: true), false, true),
            ("Vulkan_FallbackNoMdi", new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableMultiDrawIndirect: true, DisableDrawIndirectCount: true, DisableBindlessTextures: true), false, false),
        };

        foreach (var (name, vkOpts, expectCount, expectMdi) in modes)
        {
            using var vk = new VulkanPreviewDevice(vkOpts);
            using var sr = new ShaderPreviewRenderer.SceneRenderer(vk);
            scene.Upload(sr);
            for (int f = 0; f < frameCount; f++)
            {
                var (v, p, e) = frameCameras[f];
                var frame = sr.Render(frameDraws[f], v, p, e, width, height, 0f, CancellationToken.None, cullOpts, null, scene.Near, scene.Far);
                var (mae, maxDiff) = ComparePixels(frame.RgbaPixels.ToArray(), refFrames[f]);
                _output.WriteLine($"GpuCull [{name}] frame {f}: hiz={sr.LastGpuHiZBuildActive}, rescue={sr.LastGpuPhase2RescueDispatched}, mdi={sr.LastFrameMdiCallCount}, count={sr.LastFrameMdiCountActive}, ind={sr.LastIndirectDrawCount}, mae={mae:F4}, maxDiff={maxDiff}");

                Assert.Equal(0, maxDiff);
                Assert.Equal(0.0, mae);
                Assert.True(sr.LastGpuHiZBuildActive, $"Expected Hi-Z build active on Vulkan in {name} frame {f}.");
                Assert.True(sr.LastIndirectDrawCount > 0, $"Expected indirect draws > 0 in {name} frame {f}.");
                if (f == 0)
                {
                    Assert.False(sr.LastGpuPhase2RescueDispatched, $"Expected no rescue pass without prior Hi-Z history on frame 0 in {name}.");
                }
                else if (f == 1)
                {
                    Assert.False(sr.LastGpuPhase2RescueDispatched, $"Expected static identical frame 1 to skip redundant rescue pass in {name}.");
                }
                else
                {
                    Assert.True(sr.LastGpuPhase2RescueDispatched, $"Expected rescue pass on frame {f} in {name}.");
                }
                if (expectMdi && vk.Capabilities.SupportsMultiDrawIndirect && vk.ContextCapabilities.DrawIndirectFirstInstance)
                {
                    Assert.True(sr.LastFrameMdiCallCount > 0);
                    if (expectCount && vk.Capabilities.SupportsIndirectCount)
                    {
                        Assert.True(sr.LastFrameMdiCountActive, $"Expected MultiDrawIndexedIndirectCount active in {name}.");
                    }
                    else if (!expectCount)
                    {
                        Assert.False(sr.LastFrameMdiCountActive, $"Expected MultiDrawIndexedIndirect (no count) in {name}.");
                    }
                }
                else if (!expectMdi)
                {
                    Assert.Equal(0, sr.LastFrameMdiCallCount);
                }
            }
        }

        // Cross-check D3D11 GPU culling parity on Windows.
        if (OperatingSystem.IsWindows())
        {
            using var d3d = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
            using var srD3d = new ShaderPreviewRenderer.SceneRenderer(d3d);
            scene.Upload(srD3d);
            for (int f = 0; f < frameCount; f++)
            {
                var (v, p, e) = frameCameras[f];
                var d3dFrame = srD3d.Render(frameDraws[f], v, p, e, width, height, 0f, CancellationToken.None, cullOpts, null, scene.Near, scene.Far);
                Assert.True(srD3d.LastGpuHiZBuildActive);
                if (f <= 1)
                {
                    Assert.False(srD3d.LastGpuPhase2RescueDispatched, $"Expected no rescue pass on D3D11 frame {f}.");
                }
                else
                {
                    Assert.True(srD3d.LastGpuPhase2RescueDispatched, $"Expected rescue pass on D3D11 frame {f}.");
                }
                var (mae, maxDiff) = ComparePixels(refFrames[f], d3dFrame.RgbaPixels.ToArray());
                Assert.True(mae <= 1.0 && maxDiff <= 16, $"D3D11 vs Vulkan GPU cull frame {f}: mae={mae:F4}, maxDiff={maxDiff}");
            }
        }
    }

    [Fact]
    public void SceneRenderer_VulkanRealInstancedMultiSubmeshMdi_MatchesD3D11AndFallback()
    {
        EnsureVulkanAvailable();

        const int width = 160;
        const int height = 120;
        const int submeshCount = 12;
        const int instancesPerSubmesh = 10;

        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(submeshCount, baseMeshKey: 500);
        var instMat = BuildPrecompiledInstancedMaterial();

        var draws = new List<Scene3DShaderDraw>(submeshCount * instancesPerSubmesh);
        int idx = 0;
        for (int sm = 0; sm < submeshCount; sm++)
        {
            for (int j = 0; j < instancesPerSubmesh; j++)
            {
                int gx = idx % 15;
                int gy = idx / 15;
                float wx = (gx - 7f) * 1.15f;
                float wy = (gy - 3.5f) * 1.15f;
                float wz = (sm % 3) * 0.8f;
                var world = NumericsMatrix4x4.CreateScale(0.38f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz);
                draws.Add(new Scene3DShaderDraw(
                    ItemIndex: idx++,
                    MaterialKey: 1,
                    MeshKey: 500 + sm,
                    WorldUnity: world,
                    ViewDepth: wz + 16f,
                    IsFallbackPbr: false,
                    CastShadows: 0,
                    ReceiveShadows: 0,
                    WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                    WorldBoundsExtentUnity: new NumericsVector3(0.45f, 0.45f, 0.45f)));
            }
        }

        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 16f), 0f, MathF.PI, (float)width / height, 0.2f, 100f);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };

        byte[] fbPixels;
        long fbDrawCalls;
        using (var vkFb = new VulkanPreviewDevice(new VulkanContextOptions(
            ForceSoftware: GraphicsTestProfile.Software, DisableMultiDrawIndirect: true, DisableDrawIndirectCount: true, DisableBindlessTextures: true)))
        using (var srFb = new ShaderPreviewRenderer.SceneRenderer(vkFb))
        {
            srFb.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            srFb.AddMaterial(1, instMat);
            srFb.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 100f);
            vkFb.ResetStats();
            fbPixels = srFb.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 100f).RgbaPixels.ToArray();
            fbDrawCalls = vkFb.Stats.DrawCalls;
        }

        byte[] mdiPixels;
        using (var vkMdi = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software)))
        using (var srMdi = new ShaderPreviewRenderer.SceneRenderer(vkMdi))
        {
            srMdi.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            srMdi.AddMaterial(1, instMat);
            srMdi.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 100f);
            vkMdi.ResetStats();
            mdiPixels = srMdi.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 100f).RgbaPixels.ToArray();
            var st = vkMdi.Stats;
            _output.WriteLine($"RealInstanced MDI: draws={st.DrawCalls} (fb={fbDrawCalls}), mdiCalls={st.MultiDrawIndirectCalls}, srMdi={srMdi.LastFrameMdiCallCount}");
            if (vkMdi.Capabilities.SupportsMultiDrawIndirect && vkMdi.ContextCapabilities.DrawIndirectFirstInstance)
            {
                Assert.True(srMdi.LastFrameMdiCallCount > 0);
                Assert.True(st.MultiDrawIndirectCalls > 0);
                Assert.True(st.DrawCalls < fbDrawCalls);
            }
            Assert.Equal(0L, st.PipelinesCreatedDuringDraw);
            Assert.Equal(0L, st.ShaderTranslations);
        }

        var (maeFb, maxFb) = ComparePixels(mdiPixels, fbPixels);
        Assert.Equal(0, maxFb);
        Assert.Equal(0.0, maeFb);

        byte[] RenderReference(ShaderPreviewBackendKind backend)
        {
            using var device = GraphicsTestProfile.CreateDevice(backend);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            renderer.AddMaterial(1, instMat);
            var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 100f);
            Assert.True(renderer.LastFrameDrawCallCount > 0);
            return frame.RgbaPixels.ToArray();
        }

        void RequireIdentical(string pair, byte[] left, byte[] right)
        {
            Assert.Equal(width * height * 4, left.Length);
            Assert.Equal(left.Length, right.Length);
            var (mae, max) = ComparePixels(left, right);
            _output.WriteLine($"{pair}: MAE={mae:F6}, max={max}");
            Assert.Equal(0, max);
            Assert.Equal(0.0, mae);
        }

        if (OperatingSystem.IsWindows())
        {
            var d3dPixels = RenderReference(ShaderPreviewBackendKind.Direct3D11);
            if (GraphicsTestProfile.Software)
            {
                // Vulkan MDI and individual draws were compared on lavapipe above.
                // WARP cannot run Vulkan. Compare its two Direct3D APIs on the same adapter.
                var (mae, max) = ComparePixels(mdiPixels, d3dPixels);
                _output.WriteLine($"Different adapters (lavapipe/WARP): MAE={mae:F6}, max={max}");
                RequireIdentical("WARP D3D11/D3D12", d3dPixels, RenderReference(ShaderPreviewBackendKind.Direct3D12));
            }
            else
            {
                RequireIdentical("Vulkan/D3D11", mdiPixels, d3dPixels);
            }
        }
    }

    public static TheoryData<ShaderPreviewBackendKind> ScenePassBackends
    {
        get
        {
            var cases = new TheoryData<ShaderPreviewBackendKind> { ShaderPreviewBackendKind.Vulkan };
            if (OperatingSystem.IsWindows())
                cases.Add(ShaderPreviewBackendKind.Direct3D11);
            return cases;
        }
    }

    private static IShaderPreviewDevice CreateScenePassDevice(ShaderPreviewBackendKind backend) =>
        GraphicsTestProfile.CreateDevice(backend);

    [Theory]
    [MemberData(nameof(ScenePassBackends))]
    public void SceneRenderer_GpuOcclusionCulling_StaticCameraAdvancingTime_SkipsRescueForStaticAndRescuesAnimated(ShaderPreviewBackendKind backend)
    {
        const int width = 160;
        const int height = 120;
        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 4f), 0f, MathF.PI, (float)width / height, 0.2f, 100f);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = true
        };

        float[] quadVerts =
        [
            -1f, -1f, 0f, 0f, 0f, 1f, 0f, 0f,
             1f, -1f, 0f, 0f, 0f, 1f, 1f, 0f,
             1f,  1f, 0f, 0f, 0f, 1f, 1f, 1f,
            -1f,  1f, 0f, 0f, 0f, 1f, 0f, 1f
        ];
        int[] quadIdx = [0, 1, 2, 0, 2, 3];
        var draws = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.Identity,
                ViewDepth: 4f,
                WorldCenterUnity: NumericsVector3.Zero,
                WorldBoundsExtentUnity: new NumericsVector3(1f, 1f, 0.1f))
        };

        var staticMat = BuildSyntheticUrpSolidScene("Synthetic/StaticOpaque", new NumericsVector4(0.2f, 0.7f, 0.3f, 1f), isAnimated: false);
        var animatedMat = BuildSyntheticUrpSolidScene("Synthetic/AnimatedOpaque", new NumericsVector4(0.8f, 0.4f, 0.1f, 1f), isAnimated: true);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(),
            HasRenderSettings = true
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], false, env, eye);

        using (var dev = CreateScenePassDevice(backend))
        using (var srStatic = new ShaderPreviewRenderer.SceneRenderer(dev))
        {
            srStatic.AddMesh(1, quadVerts, quadIdx);
            srStatic.AddMaterial(1, staticMat);
            byte[]? prevStatic = null;
            for (int f = 0; f < 3; f++)
            {
                var frame = srStatic.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, opts, lighting, 0.2f, 100f);
                Assert.True(srStatic.LastGpuHiZBuildActive);
                Assert.False(srStatic.LastGpuPhase2RescueDispatched,
                    $"[{dev.BackendName}] Frame {f}: static non-animated scene must not dispatch rescue when only Time advances.");
                if (prevStatic != null)
                {
                    var (mae, maxDiff) = ComparePixels(frame.RgbaPixels.ToArray(), prevStatic);
                    Assert.Equal(0, maxDiff);
                    Assert.Equal(0.0, mae);
                }
                prevStatic = frame.RgbaPixels.ToArray();
            }
        }

        using (var dev = CreateScenePassDevice(backend))
        using (var srAnim = new ShaderPreviewRenderer.SceneRenderer(dev))
        {
            srAnim.AddMesh(1, quadVerts, quadIdx);
            srAnim.AddMaterial(1, animatedMat);
            for (int f = 0; f < 3; f++)
            {
                srAnim.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, opts, lighting, 0.2f, 100f);
                Assert.True(srAnim.LastGpuHiZBuildActive);
                if (f == 0)
                {
                    Assert.False(srAnim.LastGpuPhase2RescueDispatched);
                }
                else
                {
                    Assert.True(srAnim.LastGpuPhase2RescueDispatched,
                        $"[{dev.BackendName}] Frame {f}: animated opaque scene must dispatch rescue when Time advances.");
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(ScenePassBackends))]
    public void SceneRenderer_GpuOcclusionCulling_FrameLevelHiZProvenance_DetectsRemovedPass(ShaderPreviewBackendKind backend)
    {
        const int width = 128;
        const int height = 128;
        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 4f), 0f, MathF.PI, 1f, 0.2f, 100f);
        var optsCull = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = true
        };
        var optsNoCull = optsCull with { EnableGpuOcclusionCulling = false };

        float[] quadVerts =
        [
            -1f, -1f, 0f, 0f, 0f, 1f, 0f, 0f,
             1f, -1f, 0f, 0f, 0f, 1f, 1f, 0f,
             1f,  1f, 0f, 0f, 0f, 1f, 1f, 1f,
            -1f,  1f, 0f, 0f, 0f, 1f, 0f, 1f
        ];
        int[] quadIdx = [0, 1, 2, 0, 2, 3];
        var passAMat = BuildSyntheticUrpSolidScene("Synthetic/PassA", new NumericsVector4(0.15f, 0.75f, 0.25f, 1f), isAnimated: false);
        var passBGammaMat = BuildSyntheticUrpSolidScene("Synthetic/PassBGamma", new NumericsVector4(0.9f, 0.2f, 0.1f, 1f), isAnimated: false) with
        {
            LinearColorSpace = false
        };
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(),
            HasRenderSettings = true
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], false, env, eye);

        var passAOnly = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 4f,
                WorldCenterUnity: NumericsVector3.Zero, WorldBoundsExtentUnity: new NumericsVector3(1f, 1f, 0.1f))
        };
        var passAAndB = new[]
        {
            passAOnly[0],
            new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.CreateTranslation(0f, 0f, 1.5f), ViewDepth: 2.5f,
                WorldCenterUnity: new NumericsVector3(0f, 0f, 1.5f), WorldBoundsExtentUnity: new NumericsVector3(1f, 1f, 0.1f))
        };

        using var devCull = CreateScenePassDevice(backend);
        using var srCull = new ShaderPreviewRenderer.SceneRenderer(devCull);
        srCull.AddMesh(1, quadVerts, quadIdx);
        srCull.AddMaterial(1, passAMat);
        srCull.AddMaterial(2, passBGammaMat);

        srCull.Render(passAAndB, view, proj, eye, width, height, 0f, CancellationToken.None, optsCull, lighting, 0.2f, 100f);
        Assert.True(srCull.LastGpuHiZBuildActive);
        Assert.False(srCull.LastGpuPhase2RescueDispatched);

        // Removing Pass B must invalidate frame-level Hi-Z provenance for Pass A as well.
        var afterRemoveCull = srCull.Render(passAOnly, view, proj, eye, width, height, 0f, CancellationToken.None, optsCull, lighting, 0.2f, 100f).RgbaPixels.ToArray();
        Assert.True(srCull.LastGpuHiZBuildActive);
        Assert.True(srCull.LastGpuPhase2RescueDispatched);

        using var devRef = CreateScenePassDevice(backend);
        using var srRef = new ShaderPreviewRenderer.SceneRenderer(devRef);
        srRef.AddMesh(1, quadVerts, quadIdx);
        srRef.AddMaterial(1, passAMat);
        var afterRemoveRef = srRef.Render(passAOnly, view, proj, eye, width, height, 0f, CancellationToken.None, optsNoCull, lighting, 0.2f, 100f).RgbaPixels.ToArray();
        var (mae, maxDiff) = ComparePixels(afterRemoveCull, afterRemoveRef);
        Assert.Equal(0, maxDiff);
        Assert.Equal(0.0, mae);
    }

    [Theory]
    [MemberData(nameof(ScenePassBackends))]
    public void SceneRenderer_GpuOcclusionCulling_MissingFrameProducerSigAndStaticSnapshotGuard(ShaderPreviewBackendKind backend)
    {
        const int width = 128;
        const int height = 128;
        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 4f), 0f, MathF.PI, 1f, 0.2f, 100f);
        var optsCull = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = true
        };

        float[] quadVerts =
        [
            -1f, -1f, 0f, 0f, 0f, 1f, 0f, 0f,
             1f, -1f, 0f, 0f, 0f, 1f, 1f, 0f,
             1f,  1f, 0f, 0f, 0f, 1f, 1f, 1f,
            -1f,  1f, 0f, 0f, 0f, 1f, 0f, 1f
        ];
        int[] quadIdx = [0, 1, 2, 0, 2, 3];
        var staticMat = BuildSyntheticUrpSolidScene("Synthetic/ProvStatic", new NumericsVector4(0.2f, 0.7f, 0.3f, 1f), isAnimated: false);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(),
            HasRenderSettings = true
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], false, env, eye);
        var draws = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 4f,
                WorldCenterUnity: NumericsVector3.Zero, WorldBoundsExtentUnity: new NumericsVector3(1f, 1f, 0.1f))
        };

        using var dev = CreateScenePassDevice(backend);
        using var sr = new ShaderPreviewRenderer.SceneRenderer(dev);
        sr.AddMesh(1, quadVerts, quadIdx);
        sr.AddMaterial(1, staticMat);

        sr.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, optsCull, lighting, 0.2f, 100f);
        Assert.True(sr.LastGpuHiZBuildActive);
        Assert.False(sr.LastGpuPhase2RescueDispatched);

        const System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var srType = typeof(ShaderPreviewRenderer.SceneRenderer);
        var frameCtxType = srType.GetNestedType("SceneFrameContext", System.Reflection.BindingFlags.NonPublic)!;
        var frameCtx = Activator.CreateInstance(frameCtxType)!;
        frameCtxType.GetField("Width")!.SetValue(frameCtx, width);
        frameCtxType.GetField("Height")!.SetValue(frameCtx, height);
        frameCtxType.GetField("Near")!.SetValue(frameCtx, 0.2f);
        frameCtxType.GetField("Far")!.SetValue(frameCtx, 100f);
        frameCtxType.GetField("View")!.SetValue(frameCtx, view);
        frameCtxType.GetField("RenderProjection")!.SetValue(frameCtx, proj);
        frameCtxType.GetField("ViewProj")!.SetValue(frameCtx, view * proj);
        frameCtxType.GetField("Eye")!.SetValue(frameCtx, eye);
        frameCtxType.GetField("SceneLighting")!.SetValue(frameCtx, lighting);
        frameCtxType.GetField("Options")!.SetValue(frameCtx, optsCull);

        var prevSigField = srType.GetField("_prevHiZFrameProducerSig", bf)!;
        var prevSigSetField = srType.GetField("_prevHiZFrameProducerSigSet", bf)!;
        var frameSigSetField = srType.GetField("_frameProducerSigSet", bf)!;
        var renderSeqField = srType.GetField("_renderCallSeq", bf)!;
        var rescueProp = srType.GetProperty("LastGpuPhase2RescueDispatched", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var target = (GpuTextureHandle)srType.GetField("_target", bf)!.GetValue(sr)!;
        var depthTex = (GpuTextureHandle)srType.GetField("_depthTexture", bf)!.GetValue(sr)!;
        var opaqueList = srType.GetField("_opaqueLinearScratch", bf)!.GetValue(sr)!;
        var savedPrevSig = prevSigField.GetValue(sr)!;
        Assert.True((bool)prevSigSetField.GetValue(sr)!);
        var savedProj = (NumericsMatrix4x4)srType.GetField("_prevHiZProjection", bf)!.GetValue(sr)!;
        var savedViewProj = (NumericsMatrix4x4)srType.GetField("_prevHiZViewProj", bf)!.GetValue(sr)!;
        var savedEye = (NumericsVector3)srType.GetField("_prevHiZEye", bf)!.GetValue(sr)!;
        frameCtxType.GetField("RenderProjection")!.SetValue(frameCtx, savedProj);
        frameCtxType.GetField("ViewProj")!.SetValue(frameCtx, savedViewProj);
        frameCtxType.GetField("Eye")!.SetValue(frameCtx, savedEye);

        var beginFrame = srType.GetMethod("BeginGpuOcclusionFrame", bf)!;
        var setSig = srType.GetMethod("SetFrameHiZProducerSignature", bf)!;
        var drawCulled = srType.GetMethod("DrawOpaqueListGpuCulled", bf)!;
        var endPasses = srType.GetMethod("EndGpuOcclusionOpaquePasses", bf)!;
        var captureSnapshot = srType.GetMethod("CaptureStaticOnlyHiZSnapshot", bf)!;
        var buildHiZ = srType.GetMethod("BuildHiZPyramid", bf)!;
        var emptySlice = Activator.CreateInstance(srType.GetNestedType("CbRingSlice", System.Reflection.BindingFlags.NonPublic)!, 0, 0)!;

        // Without SetFrameHiZProducerSignature, rescue must not be suppressed even for identical draws.
        renderSeqField.SetValue(sr, (long)renderSeqField.GetValue(sr)! + 1L);
        rescueProp.SetValue(sr, false);
        beginFrame.Invoke(sr, [frameCtx]);
        Assert.False((bool)frameSigSetField.GetValue(sr)!);
        drawCulled.Invoke(sr, [target, opaqueList, frameCtx, new BitsetReadOnlySet(), CancellationToken.None, default(GpuTextureHandle), null, false, false, false, null]);
        Assert.True(sr.LastGpuPhase2RescueDispatched);
        endPasses.Invoke(sr, [frameCtx]);
        Assert.False((bool)prevSigSetField.GetValue(sr)!);

        // Next frame cannot suppress rescue either when previous frame lacked verified frame provenance.
        renderSeqField.SetValue(sr, (long)renderSeqField.GetValue(sr)! + 1L);
        rescueProp.SetValue(sr, false);
        beginFrame.Invoke(sr, [frameCtx]);
        setSig.Invoke(sr, [frameCtx, savedPrevSig, 0, 0, width, height, false]);
        drawCulled.Invoke(sr, [target, opaqueList, frameCtx, new BitsetReadOnlySet(), CancellationToken.None, default(GpuTextureHandle), null, false, false, false, null]);
        Assert.True(sr.LastGpuPhase2RescueDispatched);

        // After static snapshot capture, overwriting _currHiZTexture throws and rescue uses _scratchHiZTexture instead.
        captureSnapshot.Invoke(sr, [frameCtx]);
        var currHiZ = (GpuTextureHandle)srType.GetField("_currHiZTexture", bf)!.GetValue(sr)!;
        var tie = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            buildHiZ.Invoke(sr, [depthTex, currHiZ, width, height, true, emptySlice]));
        Assert.IsType<InvalidOperationException>(tie.InnerException);

        rescueProp.SetValue(sr, false);
        drawCulled.Invoke(sr, [target, opaqueList, frameCtx, new BitsetReadOnlySet(), CancellationToken.None, default(GpuTextureHandle), null, false, false, false, null]);
        Assert.True(sr.LastGpuPhase2RescueDispatched);
        var scratchHiZ = (GpuTextureHandle)srType.GetField("_scratchHiZTexture", bf)!.GetValue(sr)!;
        Assert.True(scratchHiZ.IsValid);
        Assert.NotEqual(currHiZ, scratchHiZ);
        endPasses.Invoke(sr, [frameCtx]);
    }

    [Theory]
    [MemberData(nameof(ScenePassBackends))]
    public void SceneRenderer_GpuOcclusionCulling_MixedStaticAndAnimated_SkipsRescueAndMatchesReference(ShaderPreviewBackendKind backend)
    {
        const int width = 128;
        const int height = 128;
        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 4f), 0f, MathF.PI, 1f, 0.2f, 100f);
        var optsCull = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = true
        };
        var optsNoCull = optsCull with { EnableGpuOcclusionCulling = false };

        float[] quadVerts =
        [
            -1f, -1f, 0f, 0f, 0f, 1f, 0f, 0f,
             1f, -1f, 0f, 0f, 0f, 1f, 1f, 0f,
             1f,  1f, 0f, 0f, 0f, 1f, 1f, 1f,
            -1f,  1f, 0f, 0f, 0f, 1f, 0f, 1f
        ];
        int[] quadIdx = [0, 1, 2, 0, 2, 3];
        var staticMat = BuildSyntheticUrpSolidScene("Synthetic/MixedStatic", new NumericsVector4(0.2f, 0.7f, 0.3f, 1f), isAnimated: false);
        var animMat = BuildSyntheticUrpSolidScene("Synthetic/MixedAnim", new NumericsVector4(0.85f, 0.45f, 0.1f, 1f), isAnimated: true);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(),
            HasRenderSettings = true
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], false, env, eye);

        var draws = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 4f,
                WorldCenterUnity: NumericsVector3.Zero, WorldBoundsExtentUnity: new NumericsVector3(1f, 1f, 0.1f)),
            new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.CreateScale(0.35f) * NumericsMatrix4x4.CreateTranslation(0.4f, 0f, 0.5f), ViewDepth: 3.5f,
                WorldCenterUnity: new NumericsVector3(0.4f, 0f, 0.5f), WorldBoundsExtentUnity: new NumericsVector3(0.35f, 0.35f, 0.1f))
        };

        using var devCull = CreateScenePassDevice(backend);
        using var srCull = new ShaderPreviewRenderer.SceneRenderer(devCull);
        srCull.AddMesh(1, quadVerts, quadIdx);
        srCull.AddMaterial(1, staticMat);
        srCull.AddMaterial(2, animMat);

        byte[]? lastCull = null;
        for (int f = 0; f < 3; f++)
        {
            lastCull = srCull.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, optsCull, lighting, 0.2f, 100f).RgbaPixels.ToArray();
            Assert.True(srCull.LastGpuHiZBuildActive);
            Assert.False(srCull.LastGpuPhase2RescueDispatched,
                $"Frame {f}: static-only Hi-Z must keep rescue disabled when advancing Time with mixed static and animated opaques.");
        }

        using var devRef = CreateScenePassDevice(backend);
        using var srRef = new ShaderPreviewRenderer.SceneRenderer(devRef);
        srRef.AddMesh(1, quadVerts, quadIdx);
        srRef.AddMaterial(1, staticMat);
        srRef.AddMaterial(2, animMat);
        var refPixels = srRef.Render(draws, view, proj, eye, width, height, 2 * 0.016f, CancellationToken.None, optsNoCull, lighting, 0.2f, 100f).RgbaPixels.ToArray();
        var (mae, maxDiff) = ComparePixels(lastCull!, refPixels);
        Assert.Equal(0, maxDiff);
        Assert.Equal(0.0, mae);
    }

    [Theory]
    [MemberData(nameof(ScenePassBackends))]
    public void SceneRenderer_UrpCameraDepthOpaqueSplit_EliminatesPrepassAndSamplesOpaqueDepth(ShaderPreviewBackendKind backend)
    {
        const int width = 128;
        const int height = 128;
        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 4f), 0f, MathF.PI, 1f, 0.2f, 100f);
        var optsNoCull = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };
        var optsCull = optsNoCull with { EnableGpuOcclusionCulling = true };

        float[] quadVerts =
        [
            -1f, -1f, 0f, 0f, 0f, 1f, 0f, 0f,
             1f, -1f, 0f, 0f, 0f, 1f, 1f, 0f,
             1f,  1f, 0f, 0f, 0f, 1f, 1f, 1f,
            -1f,  1f, 0f, 0f, 0f, 1f, 0f, 1f
        ];
        int[] quadIdx = [0, 1, 2, 0, 2, 3];

        var bgMat = BuildSyntheticUrpSolidScene("Synthetic/UrpBgOpaque", new NumericsVector4(0.1f, 0.2f, 0.8f, 1f), isAnimated: false);
        var depthReaderMat = BuildSyntheticUrpDepthReaderScene("Synthetic/UrpDepthReaderOpaque", depthScale: 8f);
        var draws = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.CreateScale(10f, 10f, 1f),
                ViewDepth: 4f,
                WorldCenterUnity: NumericsVector3.Zero,
                WorldBoundsExtentUnity: new NumericsVector3(10f, 10f, 0.1f)),
            new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.CreateScale(1.5f, 1.5f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 2f),
                ViewDepth: 2f,
                WorldCenterUnity: new NumericsVector3(0f, 0f, 2f),
                WorldBoundsExtentUnity: new NumericsVector3(1.5f, 1.5f, 0.1f))
        };

        var envNoPreOpaque = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(),
            HasRenderSettings = true
        };
        var envWithPreOpaque = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(),
            HasRenderSettings = true,
            RendererFeatures =
            [
                new Scene3DRendererFeatureDescriptor(
                    Name: "PreOpaqueDepthConsumer",
                    ClassName: "UnityEngine.Rendering.Universal.FullScreenPassRendererFeature",
                    AssemblyName: "Unity.RenderPipelines.Universal.Runtime",
                    Kind: Scene3DUrpFeatureKind.FullScreenPass,
                    IsActive: true,
                    RenderPassEvent: (int)UrpRenderPassEvent.BeforeRenderingOpaques,
                    OrderIndex: 1,
                    SupportKind: Scene3DRendererFeatureSupportKind.Supported,
                    Detail: "Pre-opaque depth consumer",
                    FullScreenRequirements: 1,
                    FullScreenPassIndex: 0)
            ]
        };

        var lightingNoPre = Scene3DSceneBuilder.ComputeEffectiveLighting([], false, envNoPreOpaque, eye);
        var lightingWithPre = Scene3DSceneBuilder.ComputeEffectiveLighting([], false, envWithPreOpaque, eye);

        int centerOffset = ((height / 2) * width + (width / 2)) * 4;
        byte[] splitPixels;
        byte splitCenterR;
        using (var dev = CreateScenePassDevice(backend))
        using (var srSplit = new ShaderPreviewRenderer.SceneRenderer(dev))
        {
            srSplit.AddMesh(1, quadVerts, quadIdx);
            srSplit.AddMaterial(1, bgMat);
            srSplit.AddMaterial(2, depthReaderMat);

            var splitFrame = srSplit.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, optsNoCull, lightingNoPre, 0.2f, 100f);
            Assert.False(srSplit.LastUrpDepthPrepassRan, $"[{dev.BackendName}] Expected CPU depth prepass to be skipped without pre-opaque consumers.");
            Assert.Equal(2, srSplit.LastFrameDrawCallCount);
            splitPixels = splitFrame.RgbaPixels.ToArray();
            splitCenterR = splitPixels[centerOffset];
            Assert.True(splitCenterR > 80,
                $"[{dev.BackendName}] Expected split camera-depth opaque draw to sample real background depth, got R={splitCenterR}.");
        }

        using (var dev = CreateScenePassDevice(backend))
        using (var srSplitGpuCull = new ShaderPreviewRenderer.SceneRenderer(dev))
        {
            srSplitGpuCull.AddMesh(1, quadVerts, quadIdx);
            srSplitGpuCull.AddMaterial(1, bgMat);
            srSplitGpuCull.AddMaterial(2, depthReaderMat);
            for (int f = 0; f < 3; f++)
            {
                var cullFrame = srSplitGpuCull.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, optsCull, lightingNoPre, 0.2f, 100f);
                Assert.False(srSplitGpuCull.LastUrpDepthPrepassRan);
                Assert.False(srSplitGpuCull.LastGpuPhase2RescueDispatched,
                    $"[{dev.BackendName}] Frame {f}: expected static split pass with advancing Time to skip rescue.");
                var (mae, maxDiff) = ComparePixels(cullFrame.RgbaPixels.ToArray(), splitPixels);
                Assert.Equal(0, maxDiff);
                Assert.Equal(0.0, mae);
            }
        }

        using (var dev = CreateScenePassDevice(backend))
        using (var srPrepass = new ShaderPreviewRenderer.SceneRenderer(dev))
        {
            srPrepass.AddMesh(1, quadVerts, quadIdx);
            srPrepass.AddMaterial(1, bgMat);
            srPrepass.AddMaterial(2, depthReaderMat);
            var preFrame = srPrepass.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, optsNoCull, lightingWithPre, 0.2f, 100f);
            Assert.True(srPrepass.LastUrpDepthPrepassRan, $"[{dev.BackendName}] Expected CPU depth prepass when a genuine pre-opaque consumer exists.");
            Assert.Equal(4, srPrepass.LastFrameDrawCallCount);
            byte preCenterR = preFrame.RgbaPixels[centerOffset];
            Assert.True(preCenterR > splitCenterR,
                $"[{dev.BackendName}] Expected prepass self-depth R={preCenterR} > split background-depth R={splitCenterR}.");
        }
    }

    [Fact]
    public void SceneRenderer_VulkanMdiAndGpuCulling_RepeatedLifecycleDispose_NoLeaksOrErrors()
    {
        EnsureVulkanAvailable();

        const int width = 96;
        const int height = 72;
        var scene = BuildFrontOccluderDisocclusionScene(width, height);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = true
        };

        byte[]? firstHashPixels = null;
        for (int cycle = 0; cycle < 3; cycle++)
        {
            using var vk = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software));
            using var sr = new ShaderPreviewRenderer.SceneRenderer(vk);
            scene.Upload(sr);
            var (v, p, e) = scene.Cameras[0];
            _ = sr.Render(scene.Draws, v, p, e, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            var frame = sr.Render(scene.Draws, v, p, e, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            byte[] px = frame.RgbaPixels.ToArray();
            if (firstHashPixels == null)
            {
                firstHashPixels = px;
            }
            else
            {
                var (_, maxDiff) = ComparePixels(px, firstHashPixels);
                Assert.Equal(0, maxDiff);
            }
        }
    }

    [Fact]
    public void SceneRenderer_VulkanMdi_HdrpPhysicalExposure_MatchesNonMdiAndD3D11()
    {
        EnsureVulkanAvailable();

        const int width = 128;
        const int height = 96;
        const int matCount = 8;
        const int submeshCount = 4;
        const int drawCount = 32;

        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(submeshCount, baseMeshKey: 600);
        var textures = new ShaderPreviewTexture[matCount];
        for (int m = 0; m < matCount; m++)
        {
            textures[m] = CreateCheckerTexture(16, 16, m + 53);
        }

        var draws = new Scene3DShaderDraw[drawCount];
        int cols = 8;
        int rows = 4;
        for (int i = 0; i < drawCount; i++)
        {
            int gx = i % cols;
            int gy = i / cols;
            float wx = (gx - (cols - 1) * 0.5f) * 1.15f;
            float wy = (gy - (rows - 1) * 0.5f) * 1.15f;
            float wz = (i % 3) * 0.4f;
            var world = NumericsMatrix4x4.CreateScale(0.42f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz);
            draws[i] = new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: 1 + (i % matCount),
                MeshKey: 600 + (i % submeshCount),
                WorldUnity: world,
                ViewDepth: 11f - wz,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.5f, 0.5f, 0.5f));
        }

        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 11f), 0f, MathF.PI, (float)width / height, 0.2f, 120f);
        var sunLight = new Scene3DLightInfo(
            Name: "HdrpMdiSun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: NumericsVector3.Normalize(new NumericsVector3(0.25f, -0.75f, -0.6f)),
            ColorRgb: NumericsVector3.One,
            Intensity: 100000f,
            Range: 0f,
            IsEnabled: true);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true,
                    Priority: 0f,
                    Weight: 1f,
                    BlendDistance: 0f,
                    Layer: 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.PhysicallyBased),
                    PhysicallyBasedSky: new(
                        Sky: new Scene3DHdrpSkyBaseOverride(
                            Rotation: 0f,
                            IntensityMode: Scene3DHdrpSkyIntensityMode.Exposure,
                            Exposure: 11f,
                            Multiplier: 1f,
                            UpperHemisphereLuxValue: null,
                            DesiredLuxValue: null)),
                    Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 13f),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.Aces))
            ])
        };
        var sceneLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sunLight], useSceneLights: true, env, eye);

        void UploadScene(ShaderPreviewRenderer.SceneRenderer renderer)
        {
            renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            for (int m = 0; m < matCount; m++)
            {
                float hue = (m / (float)matCount) * MathF.PI * 2f;
                var tint = new NumericsVector4(
                    0.35f + 0.35f * MathF.Cos(hue),
                    0.35f + 0.35f * MathF.Cos(hue + 2.094f),
                    0.35f + 0.35f * MathF.Cos(hue + 4.188f),
                    1f);
                var emission = (m % 4 == 0) ? new NumericsVector4(1500f, 900f, 300f, 1f) : NumericsVector4.Zero;
                renderer.UploadFallbackSceneTexture(m, textures[m], srgb: true);
                renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                    BaseColorLinear: tint,
                    EmissionColorLinear: emission,
                    UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                    Metallic: 0.25f + (m % 4) * 0.2f,
                    Smoothness: 0.45f + (m % 4) * 0.15f,
                    BaseMapTextureIndex: m));
            }
        }

        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };

        var repeated = draws.Select(d => d with { MeshKey = 600 }).ToArray();
        var paired = draws.Select((d, i) => d with { MeshKey = 600 + i / 4 % 2, ViewDepth = 11f }).ToArray();
        byte[] repeatedReference, pairedReference;
        byte[] nonMdiPixels;
        using (var vkFb = new VulkanPreviewDevice(new VulkanContextOptions(
            ForceSoftware: GraphicsTestProfile.Software,
            DisableMultiDrawIndirect: true,
            DisableDrawIndirectCount: true,
            DisableBindlessTextures: true)))
        using (var srFb = new ShaderPreviewRenderer.SceneRenderer(vkFb))
        {
            UploadScene(srFb);
            nonMdiPixels = srFb.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f).RgbaPixels.ToArray();
            Assert.Equal(0, srFb.LastFrameMdiCallCount);
            repeatedReference = srFb.Render(repeated, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f).RgbaPixels;
            pairedReference = srFb.Render(paired, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f).RgbaPixels;
        }

        byte[] mdiPixels;
        using (var vkMdi = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software)))
        using (var srMdi = new ShaderPreviewRenderer.SceneRenderer(vkMdi))
        {
            UploadScene(srMdi);
            mdiPixels = srMdi.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f).RgbaPixels.ToArray();
            if (vkMdi.Capabilities.SupportsMultiDrawIndirect && vkMdi.ContextCapabilities.DrawIndirectFirstInstance)
            {
                Assert.True(srMdi.LastFrameMdiCallCount > 0, "Expected Vulkan MDI to be active for HDRP FallbackPBR scene.");
                Assert.Equal(drawCount, srMdi.LastFrameMdiDrawCount);
                var instanced = srMdi.Render(repeated, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f);
                Assert.Equal(repeatedReference, instanced.RgbaPixels);
                Assert.Equal(0, srMdi.LastFrameMdiCallCount);
                Assert.Equal(drawCount, srMdi.LastFrameInstancedInstanceCount);
                var merged = srMdi.Render(paired, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f);
                Assert.Equal(pairedReference, merged.RgbaPixels);
                if (srMdi.UsesVulkanBindlessMdi)
                {
                    Assert.Equal(drawCount, srMdi.LastFrameMdiDrawCount);
                    Assert.InRange(srMdi.LastFrameMdiCommandCount, 2, drawCount - 1);
                    srMdi.ForceDisableInstancing = true;
                    var individual = srMdi.Render(paired, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f);
                    Assert.Equal(pairedReference, individual.RgbaPixels);
                    Assert.Equal(drawCount, srMdi.LastFrameMdiCommandCount);
                    Assert.Equal(0, srMdi.LastFrameInstancedInstanceCount);
                }
            }
        }

        var (maeMdi, maxMdi) = ComparePixels(mdiPixels, nonMdiPixels);
        _output.WriteLine($"HDRP FallbackPBR Vulkan MDI vs non-MDI: MAE={maeMdi:F4}, maxDiff={maxMdi}");
        Assert.Equal(0, maxMdi);
        Assert.Equal(0.0, maeMdi);

        // Also confirm MDI-only (bindless disabled) matches bit-for-bit under physical HDRP exposure.
        using (var vkMdiOnly = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software, DisableBindlessTextures: true)))
        using (var srMdiOnly = new ShaderPreviewRenderer.SceneRenderer(vkMdiOnly))
        {
            UploadScene(srMdiOnly);
            var mdiOnlyPixels = srMdiOnly.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f).RgbaPixels.ToArray();
            var (maeOnly, maxOnly) = ComparePixels(mdiOnlyPixels, nonMdiPixels);
            Assert.Equal(0, maxOnly);
            Assert.Equal(0.0, maeOnly);
        }

        // Confirm physical HDRP exposure is actually applied (not washed out pure white).
        int whitePixels = 0;
        int totalPixels = width * height;
        for (int p = 0; p < mdiPixels.Length; p += 4)
        {
            if (mdiPixels[p] >= 250 && mdiPixels[p + 1] >= 250 && mdiPixels[p + 2] >= 250)
            {
                whitePixels++;
            }
        }
        double whiteRatio = whitePixels / (double)totalPixels;
        Assert.True(whiteRatio < 0.05, $"Expected properly pre-exposed HDRP FallbackPBR Vulkan MDI output (white ratio < 5%), got {whiteRatio:P2}.");

        if (OperatingSystem.IsWindows())
        {
            using var d3d = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
            using var srD3d = new ShaderPreviewRenderer.SceneRenderer(d3d);
            UploadScene(srD3d);
            var d3dPixels = srD3d.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, sceneLighting, 0.2f, 120f).RgbaPixels.ToArray();
            var (maeD3d, maxD3d) = ComparePixels(mdiPixels, d3dPixels);
            _output.WriteLine($"HDRP FallbackPBR Vulkan MDI vs D3D11: MAE={maeD3d:F4}, maxDiff={maxD3d}");
            Assert.True(maeD3d <= 1.5, $"Expected HDRP Vulkan MDI vs D3D11 MAE <= 1.5, got {maeD3d:F4}");
            Assert.True(maxD3d <= 16, $"Expected HDRP Vulkan MDI vs D3D11 maxDiff <= 16, got {maxD3d}");
        }
    }

    // -------------------------------------------------------------------------
    // Part B: DXBC -> SPIR-V & DXBC -> GLSL Translator Opcode Coverage
    // -------------------------------------------------------------------------

    [Fact]
    public void DxbcTranslators_HdrpLitPreservesBothCoarseTextureGradients()
    {
        var program = DxbcParser.Parse(HdrpDeferredLighting.LitProbeBlendFragment.Value.Bytecode);
        byte[] spirv = VulkanDxbcToSpirVTranslator.Translate(program, VulkanShaderTargetProfile.DefaultVulkan11);
        AssertValidSpirV(spirv, expectedExecutionModel: 4u);
        AssertContainsSpirVOpcode(spirv, 213u); // OpDPdxCoarse
        AssertContainsSpirVOpcode(spirv, 214u); // OpDPdyCoarse
        VerifyVulkanShaderModuleCompilesIfAvailable(spirv);
    }

    [Fact]
    public void DxbcTranslators_RwBufferUav_LoadStoreAtomicAndBufInfo_TranslateToSpirVAndGlsl()
    {
        var prog = DxbcParser.Parse(RwBufferCsDxbc);
        Assert.Equal(DxbcShaderStage.Compute, prog.Stage);

        // SPIR-V
        byte[] spv = VulkanDxbcToSpirVTranslator.Translate(prog, VulkanShaderTargetProfile.DefaultVulkan11);
        AssertValidSpirV(spv, expectedExecutionModel: 5u);
        AssertContainsSpirVOpcode(spv, 234u); // OpAtomicIAdd
        AssertContainsSpirVOpcode(spv, 68u); // OpArrayLength (bufinfo)
        VerifyVulkanShaderModuleCompilesIfAvailable(spv);

        // GLSL
        var glsl = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(RwBufferCsDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("buffer", glsl.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("atomicAdd", glsl.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains(".length()", glsl.Compute.GlslSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DxbcTranslators_TypedImageUavAtomicAndResInfo_TranslateToSpirVAndGlsl()
    {
        var prog = DxbcParser.Parse(TypedImgAtomicResInfoCsDxbc);
        Assert.Equal(DxbcShaderStage.Compute, prog.Stage);

        // SPIR-V
        byte[] spv = VulkanDxbcToSpirVTranslator.Translate(prog, VulkanShaderTargetProfile.DefaultVulkan11);
        AssertValidSpirV(spv, expectedExecutionModel: 5u);
        AssertContainsSpirVOpcode(spv, 60u);  // OpImageTexelPointer
        AssertContainsSpirVOpcode(spv, 234u); // OpAtomicIAdd
        AssertContainsSpirVOpcode(spv, 104u); // OpImageQuerySize
        VerifyVulkanShaderModuleCompilesIfAvailable(spv);

        // GLSL
        var glsl = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(
            TypedImgAtomicResInfoCsDxbc,
            GlslTargetProfile.OpenGl45Core));
        Assert.Contains("imageAtomicAdd", glsl.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("imageSize", glsl.Compute.GlslSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DxbcTranslators_AppendConsumeCounterAtomics_TranslateToSpirVAndGlsl()
    {
        var prog = DxbcParser.Parse(AppendConsumeCsDxbc);
        Assert.Equal(DxbcShaderStage.Compute, prog.Stage);

        // SPIR-V
        byte[] spv = VulkanDxbcToSpirVTranslator.Translate(prog, VulkanShaderTargetProfile.DefaultVulkan11);
        AssertValidSpirV(spv, expectedExecutionModel: 5u);
        AssertContainsSpirVOpcode(spv, 234u); // OpAtomicIAdd (alloc)
        AssertContainsSpirVOpcode(spv, 235u); // OpAtomicISub (consume)
        VerifyVulkanShaderModuleCompilesIfAvailable(spv);

        // GLSL
        var glsl = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(AppendConsumeCsDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("atomicAdd", glsl.Compute.GlslSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DxbcTranslators_SampleInfoSamplePosAndEvalOpcodes_TranslateToSpirVAndGlsl()
    {
        var prog = DxbcParser.Parse(SampleInfoPosEvalPsDxbc);
        Assert.Equal(DxbcShaderStage.Pixel, prog.Stage);

        // SPIR-V
        byte[] spv = VulkanDxbcToSpirVTranslator.Translate(prog, VulkanShaderTargetProfile.DefaultVulkan11);
        AssertValidSpirV(spv, expectedExecutionModel: 4u);
        AssertContainsSpirVOpcode(spv, 12u); // OpExtInst (GLSL.std.450 InterpolateAt*)
        VerifyVulkanShaderModuleCompilesIfAvailable(spv);

        // GLSL (paired with minimal VS)
        var glsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            SceneRendererBuiltinShaders.FallbackPbrVs,
            SampleInfoPosEvalPsDxbc,
            GlslTargetProfile.OpenGl45Core));
        Assert.NotNull(glsl.Fragment);
        string src = glsl.Fragment!.GlslSource;
        Assert.Contains("interpolateAtCentroid", src, StringComparison.Ordinal);
        Assert.Contains("interpolateAtSample", src, StringComparison.Ordinal);
        Assert.Contains("interpolateAtOffset", src, StringComparison.Ordinal);
    }

    [Fact]
    public void DxbcTranslators_SubroutineLabelCallAndCallC_TranslateToSpirVAndGlsl()
    {
        byte[] subCs = BuildMinimalSubroutineComputeDxbc();
        var prog = DxbcParser.Parse(subCs);
        Assert.Equal(DxbcShaderStage.Compute, prog.Stage);

        // SPIR-V: must emit OpFunctionCall (57) and multiple functions
        byte[] spv = VulkanDxbcToSpirVTranslator.Translate(prog, VulkanShaderTargetProfile.DefaultVulkan11);
        AssertValidSpirV(spv, expectedExecutionModel: 5u);
        AssertContainsSpirVOpcode(spv, 57u); // OpFunctionCall
        VerifyVulkanShaderModuleCompilesIfAvailable(spv);

        // GLSL: must emit subroutine definition and unconditional + conditional calls
        var glsl = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(subCs, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("void dxbc_label_0()", glsl.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("dxbc_label_0();", glsl.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("if (", glsl.Compute.GlslSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DxbcTranslators_VertexShaderLayerAndViewportOutputs_TranslateToSpirVAndGlsl()
    {
        var prog = DxbcParser.Parse(VsLayerViewportDxbc);
        Assert.Equal(DxbcShaderStage.Vertex, prog.Stage);

        // SPIR-V Vulkan 1.1 (uses SPV_EXT_shader_viewport_index_layer)
        var profile11Ext = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsShaderOutputLayer = true };
        byte[] spv11 = VulkanDxbcToSpirVTranslator.Translate(prog, profile11Ext);
        AssertValidSpirV(spv11, expectedExecutionModel: 0u);
        AssertContainsSpirVString(spv11, "SPV_EXT_shader_viewport_index_layer");

        // SPIR-V Vulkan 1.2 core (uses ShaderLayer / ShaderViewportIndex capabilities)
        var profile12Core = VulkanShaderTargetProfile.DefaultVulkan11 with
        {
            TargetApiVersion = VulkanApi.VK_API_VERSION_1_2,
            MaxSpirVVersion = 0x00010500u,
            SupportsShaderOutputLayer = true
        };
        byte[] spv12 = VulkanDxbcToSpirVTranslator.Translate(prog, profile12Core);
        AssertValidSpirV(spv12, expectedExecutionModel: 0u);

        // GLSL (OpenGL 4.5 supports vertex layer output directly)
        var glsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            VsLayerViewportDxbc,
            InstPsDxbc,
            GlslTargetProfile.OpenGl45Core));
        Assert.Contains("gl_Layer", glsl.Vertex.GlslSource, StringComparison.Ordinal);
        Assert.Contains("gl_ViewportIndex", glsl.Vertex.GlslSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DxbcTranslators_GeometryHullDomainStages_TranslateToSpirV()
    {
        var gsProg = DxbcParser.Parse(GsTriangleDxbc);
        var hsProg = DxbcParser.Parse(HsTriangleDxbc);
        var dsProg = DxbcParser.Parse(DsTriangleDxbc);

        byte[] gsSpv = VulkanDxbcToSpirVTranslator.Translate(gsProg, VulkanShaderTargetProfile.DefaultVulkan11);
        byte[] hsSpv = VulkanDxbcToSpirVTranslator.Translate(hsProg, VulkanShaderTargetProfile.DefaultVulkan11);
        byte[] dsSpv = VulkanDxbcToSpirVTranslator.Translate(dsProg, VulkanShaderTargetProfile.DefaultVulkan11);

        AssertValidSpirV(gsSpv, expectedExecutionModel: 3u); // Geometry
        AssertValidSpirV(hsSpv, expectedExecutionModel: 1u); // TessellationControl
        AssertValidSpirV(dsSpv, expectedExecutionModel: 2u); // TessellationEvaluation

        VerifyVulkanShaderModuleCompilesIfAvailable(gsSpv);
        VerifyVulkanShaderModuleCompilesIfAvailable(hsSpv);
        VerifyVulkanShaderModuleCompilesIfAvailable(dsSpv);
    }

    [Fact]
    public void DxbcTranslators_FallbackPbrMdiAndCompactComputeSpirV_ValidAndCompilableOnVulkan()
    {
        var vsProg = DxbcParser.Parse(SceneRendererBuiltinShaders.FallbackPbrVs);
        var psProg = DxbcParser.Parse(SceneRendererBuiltinShaders.FallbackPbrPs);

        var bindlessProfile = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsBindlessTextures = true };
        Assert.Throws<NotSupportedException>(() => VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(psProg, VulkanShaderTargetProfile.DefaultVulkan11, bindless: true));

        byte[] vsMdi = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(vsProg, bindlessProfile, bindless: true);
        byte[] psMdiBindless = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(psProg, bindlessProfile, bindless: true);
        byte[] psMdiNonBindless = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(psProg, VulkanShaderTargetProfile.DefaultVulkan11, bindless: false);
        byte[] compactCs = VulkanDxbcToSpirVTranslator.BuildCompactVisibleIndirectDrawsSpirV();

        AssertValidSpirV(vsMdi, expectedExecutionModel: 0u);
        AssertValidSpirV(psMdiBindless, expectedExecutionModel: 4u);
        AssertValidSpirV(psMdiNonBindless, expectedExecutionModel: 4u);
        AssertValidSpirV(compactCs, expectedExecutionModel: 5u);

        AssertContainsSpirVString(psMdiBindless, "SPV_EXT_descriptor_indexing");
        AssertDoesNotContainSpirVString(psMdiNonBindless, "SPV_EXT_descriptor_indexing");
        AssertContainsSpirVOpcode(compactCs, 234u); // OpAtomicIAdd

        VerifyVulkanShaderModuleCompilesIfAvailable(vsMdi);
        VerifyVulkanShaderModuleCompilesIfAvailable(psMdiBindless);
        VerifyVulkanShaderModuleCompilesIfAvailable(psMdiNonBindless);
        VerifyVulkanShaderModuleCompilesIfAvailable(compactCs);
    }

    [Fact]
    public void DxbcTranslators_FailClosed_OnDxilAndMalformedBytecode()
    {
        // DXIL container (DXIL FourCC, no SHDR/SHEX)
        uint[] dxilWords = [0x43425844, 0, 0, 0, 0, 1, 56, 1, 36, 0x4C495844, 12, 0, 0, 0];
        byte[] dxilBytes = MemoryMarshal.AsBytes(dxilWords.AsSpan()).ToArray();
        byte[] truncated = [0x44, 0x58, 0x42, 0x43, 0x01, 0x02];
        byte[] garbage = [0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x00, 0x00, 0x00];

        var vkTranslator = new VulkanShaderTranslator(VulkanShaderTargetProfile.DefaultVulkan11);
        Assert.Throws<NotSupportedException>(() => vkTranslator.Resolve(dxilBytes, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Pixel, "main"));
        Assert.Throws<NotSupportedException>(() => vkTranslator.Resolve(truncated, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Pixel, "main"));
        Assert.Throws<NotSupportedException>(() => vkTranslator.Resolve(garbage, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Pixel, "main"));
        Assert.Throws<InvalidDataException>(() => vkTranslator.Resolve(InstPsDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main"));

        Assert.Throws<InvalidDataException>(() => DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(dxilBytes, GlslTargetProfile.OpenGl45Core)));
        Assert.Throws<InvalidDataException>(() => DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(truncated, GlslTargetProfile.OpenGl45Core)));
        Assert.Throws<InvalidDataException>(() => DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(InstPsDxbc, InstPsDxbc, GlslTargetProfile.OpenGl45Core)));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed record SyntheticScene(
        Action<ShaderPreviewRenderer.SceneRenderer> Upload,
        Scene3DShaderDraw[] Draws,
        NumericsMatrix4x4 View,
        NumericsMatrix4x4 Proj,
        NumericsVector3 Eye,
        float Near,
        float Far);

    private sealed record MultiCameraScene(
        Action<ShaderPreviewRenderer.SceneRenderer> Upload,
        Scene3DShaderDraw[] Draws,
        (NumericsMatrix4x4 View, NumericsMatrix4x4 Proj, NumericsVector3 Eye)[] Cameras,
        float Near,
        float Far);

    private static SyntheticScene BuildMultiMaterialFallbackScene(int width, int height, int matCount, int submeshCount, int drawCount)
    {
        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(submeshCount, baseMeshKey: 100);
        var textures = new ShaderPreviewTexture[matCount];
        for (int m = 0; m < matCount; m++)
        {
            textures[m] = CreateCheckerTexture(16, 16, m + 7);
        }

        var draws = new Scene3DShaderDraw[drawCount];
        int cols = (int)MathF.Ceiling(MathF.Sqrt(drawCount * ((float)width / height)));
        int rows = (drawCount + cols - 1) / cols;
        for (int i = 0; i < drawCount; i++)
        {
            int gx = i % cols;
            int gy = i / cols;
            float wx = (gx - (cols - 1) * 0.5f) * 1.05f;
            float wy = (gy - (rows - 1) * 0.5f) * 1.05f;
            float wz = (i % 3) * 0.6f;
            var world = NumericsMatrix4x4.CreateScale(0.36f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz);
            draws[i] = new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: 1 + (i % matCount),
                MeshKey: 100 + (i % submeshCount),
                WorldUnity: world,
                ViewDepth: 12f - wz,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.45f, 0.45f, 0.45f));
        }

        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 12f), 0f, MathF.PI, (float)width / height, 0.2f, 120f);
        return new SyntheticScene(
            Upload: renderer =>
            {
                renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
                for (int m = 0; m < matCount; m++)
                {
                    float hue = (m / (float)matCount) * MathF.PI * 2f;
                    var tint = new NumericsVector4(
                        0.45f + 0.45f * MathF.Cos(hue),
                        0.45f + 0.45f * MathF.Cos(hue + 2.094f),
                        0.45f + 0.45f * MathF.Cos(hue + 4.188f),
                        1f);
                    renderer.UploadFallbackSceneTexture(m, textures[m], srgb: true);
                    renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                        BaseColorLinear: tint,
                        EmissionColorLinear: NumericsVector4.Zero,
                        UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                        Metallic: (m % 4) * 0.25f,
                        Smoothness: 0.3f + (m % 4) * 0.15f,
                        BaseMapTextureIndex: m));
                }
            },
            Draws: draws,
            View: view,
            Proj: proj,
            Eye: eye,
            Near: 0.2f,
            Far: 120f);
    }

    private static MultiCameraScene BuildFrontOccluderDisocclusionScene(int width, int height)
    {
        const int matCount = 8;
        const int submeshCount = 6;
        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(submeshCount, baseMeshKey: 300);
        var textures = new ShaderPreviewTexture[matCount];
        for (int m = 0; m < matCount; m++)
        {
            textures[m] = CreateCheckerTexture(16, 16, m + 31);
        }

        var draws = new List<Scene3DShaderDraw>(136);
        int idx = 0;
        // Front occluder wall at z = +4 (closer to camera at z = +12 looking along -Z)
        var wallWorld = NumericsMatrix4x4.CreateScale(4.8f, 3.2f, 0.3f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 4f);
        draws.Add(new Scene3DShaderDraw(
            ItemIndex: idx++,
            MaterialKey: 1,
            MeshKey: 300,
            WorldUnity: wallWorld,
            ViewDepth: 8f,
            IsFallbackPbr: true,
            CastShadows: 0,
            ReceiveShadows: 0,
            WorldCenterUnity: new NumericsVector3(0f, 0f, 4f),
            WorldBoundsExtentUnity: new NumericsVector3(5.0f, 3.4f, 0.4f)));

        // 12 visible rim spheres outside the wall
        for (int i = 0; i < 12; i++)
        {
            float a = i * (MathF.PI * 2f / 12f);
            float wx = MathF.Cos(a) * 6.5f;
            float wy = MathF.Sin(a) * 4.5f;
            float wz = 3.5f;
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: idx++,
                MaterialKey: 1 + (i % matCount),
                MeshKey: 300 + (i % submeshCount),
                WorldUnity: NumericsMatrix4x4.CreateScale(0.45f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz),
                ViewDepth: 8.5f,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.55f, 0.55f, 0.55f)));
        }

        // 120 occluded spheres behind the wall at z = -2..-3.5
        for (int k = 0; k < 120; k++)
        {
            int gx = k % 12;
            int gy = (k / 12) % 10;
            float wx = (gx - 5.5f) * 0.7f;
            float wy = (gy - 4.5f) * 0.55f;
            float wz = -2.0f - (k % 2) * 1.2f;
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: idx++,
                MaterialKey: 1 + (k % matCount),
                MeshKey: 300 + (k % submeshCount),
                WorldUnity: NumericsMatrix4x4.CreateScale(0.32f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz),
                ViewDepth: 12f - wz,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.4f, 0.4f, 0.4f)));
        }

        float aspect = (float)width / height;
        var camOccluded = CreateSceneCamera(new NumericsVector3(0f, 0f, 12f), 0f, MathF.PI, aspect, 0.2f, 120f);
        // Frame 2 shifts laterally to peek around the occluder wall, exercising Phase-2 disocclusion rescue.
        var camUncovered = CreateSceneCamera(new NumericsVector3(7.5f, 1.0f, 9.5f), -0.05f, MathF.PI + 0.55f, aspect, 0.2f, 120f);

        return new MultiCameraScene(
            Upload: renderer =>
            {
                renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
                for (int m = 0; m < matCount; m++)
                {
                    float hue = (m / (float)matCount) * MathF.PI * 2f;
                    var tint = new NumericsVector4(
                        0.45f + 0.45f * MathF.Cos(hue),
                        0.45f + 0.45f * MathF.Cos(hue + 2.094f),
                        0.45f + 0.45f * MathF.Cos(hue + 4.188f),
                        1f);
                    renderer.UploadFallbackSceneTexture(m, textures[m], srgb: true);
                    renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                        BaseColorLinear: tint,
                        EmissionColorLinear: NumericsVector4.Zero,
                        UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                        Metallic: (m % 3) * 0.25f,
                        Smoothness: 0.45f,
                        BaseMapTextureIndex: m));
                }
            },
            Draws: draws.ToArray(),
            Cameras: [camOccluded, camOccluded, camUncovered],
            Near: 0.2f,
            Far: 120f);
    }

    private static (ShaderPreviewRenderer.PositionUv0Vertex[] S0, ShaderPreviewRenderer.ShadingVertex[] S1, uint[] Indices,
        ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc[] Slices)
        BuildSharedProceduralSubmeshes(int count, int baseMeshKey)
    {
        var s0 = new List<ShaderPreviewRenderer.PositionUv0Vertex>();
        var s1 = new List<ShaderPreviewRenderer.ShadingVertex>();
        var indices = new List<uint>();
        var slices = new List<ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc>(count);

        for (int i = 0; i < count; i++)
        {
            int vBase = s0.Count;
            int iBase = indices.Count;
            int segs = 6 + (i % 4) * 2;
            int rings = 4 + (i % 3);
            float sx = 0.8f + (i % 4) * 0.08f;
            float sy = 0.8f + ((i / 4) % 3) * 0.08f;
            float sz = 0.8f + ((i / 2) % 3) * 0.08f;

            var minV = new NumericsVector3(float.PositiveInfinity);
            var maxV = new NumericsVector3(float.NegativeInfinity);

            for (int r = 0; r <= rings; r++)
            {
                float v = r / (float)rings;
                float phi = v * MathF.PI;
                for (int s = 0; s <= segs; s++)
                {
                    float u = s / (float)segs;
                    float theta = u * MathF.PI * 2f;
                    var n = new NumericsVector3(MathF.Sin(phi) * MathF.Cos(theta), MathF.Cos(phi), MathF.Sin(phi) * MathF.Sin(theta));
                    var p = new NumericsVector3(n.X * sx, n.Y * sy, n.Z * sz);
                    minV = NumericsVector3.Min(minV, p);
                    maxV = NumericsVector3.Max(maxV, p);
                    s0.Add(new ShaderPreviewRenderer.PositionUv0Vertex(p, new NumericsVector2(u, v)));
                    s1.Add(new ShaderPreviewRenderer.ShadingVertex(NumericsVector3.Normalize(n), new NumericsVector4(1, 0, 0, 1), 0xFFFFFFFFu, new NumericsVector2(u, v)));
                }
            }

            int stride = segs + 1;
            for (int r = 0; r < rings; r++)
            {
                for (int s = 0; s < segs; s++)
                {
                    uint a = (uint)(vBase + r * stride + s);
                    uint b = (uint)(vBase + (r + 1) * stride + s);
                    uint c = (uint)(vBase + (r + 1) * stride + s + 1);
                    uint d = (uint)(vBase + r * stride + s + 1);
                    indices.Add(a); indices.Add(c); indices.Add(b);
                    indices.Add(a); indices.Add(d); indices.Add(c);
                }
            }

            slices.Add(new ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc(
                baseMeshKey + i, iBase, indices.Count - iBase, minV, maxV));
        }

        return (s0.ToArray(), s1.ToArray(), indices.ToArray(), slices.ToArray());
    }

    private static ShaderPreviewTexture CreateCheckerTexture(int w, int h, int seed)
    {
        byte[] px = new byte[w * h * 4];
        byte r1 = (byte)(80 + (seed * 53) % 165);
        byte g1 = (byte)(80 + (seed * 97) % 165);
        byte b1 = (byte)(80 + (seed * 131) % 165);
        byte r2 = (byte)(255 - r1 / 2);
        byte g2 = (byte)(255 - g1 / 2);
        byte b2 = (byte)(255 - b1 / 2);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool odd = ((x >> 2) + (y >> 2)) % 2 == 1;
                int off = (y * w + x) * 4;
                px[off] = odd ? r1 : r2;
                px[off + 1] = odd ? g1 : g2;
                px[off + 2] = odd ? b1 : b2;
                px[off + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(w, h, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, px, Filter: 2, Wrap: 0, Anisotropy: 4, MipBias: 0f, Srgb: true);
    }

    private static (NumericsMatrix4x4 View, NumericsMatrix4x4 Proj, NumericsVector3 Eye) CreateSceneCamera(
        NumericsVector3 posRh, float pitchRad, float yawRad, float aspect, float near, float far)
    {
        var cam = new FreeFlyCameraState
        {
            Position = posRh,
            PitchRadians = pitchRad,
            YawRadians = yawRad,
            NearPlane = near,
            FarPlane = far
        };
        return ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(aspect), cam.Position);
    }

    private static (double Mae, int MaxDiff) ComparePixels(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long sum = 0;
        int max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            sum += d;
            if (d > max) max = d;
        }
        return (a.Length > 0 ? sum / (double)a.Length : 0.0, max);
    }

    private static ShaderPreviewScene BuildPrecompiledInstancedMaterial()
    {
        const int maxInst = 128;
        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var matCb = new ShaderPreviewBuffer("UnityPerMaterial", 2, 16, [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)]);
        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 128,
        [
            new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
        ]);
        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", 0, maxInst * 128,
        [
            new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
        ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", 0, 128, maxInst,
                [
                    new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewInstancedMember("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                ])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(NonInstVsDxbc, [nonInstPerDraw, frameCb, matCb], []);
        var instVs = new ShaderPreviewStage(InstVsDxbc, [instPerDraw, frameCb, matCb], []);
        var ps = new ShaderPreviewStage(InstPsDxbc, [], []);
        var pass = new SyntheticPassDef("UniversalForward", "UniversalForward",
            [([], nonInstVs), (["INSTANCING_ON"], instVs)],
            [([], ps), (["INSTANCING_ON"], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [pass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/InstancedMdiTest", [sub], new Dictionary<string, NumericsVector4>
        {
            ["_BaseColor"] = new NumericsVector4(0.35f, 0.72f, 0.92f, 1f)
        });
        return ShaderPreviewService.PrepareFromReader(reader, sceneOptions: Scene3DShaderPrepareOptions.Default);
    }

    private static ShaderPreviewScene BuildSyntheticUrpSolidScene(string name, NumericsVector4 color, bool isAnimated)
    {
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = true,
            Blend = false
        };
        var pass = new LegacyShaderPreviewPass(name, "UniversalForward", "UniversalForward", [], state,
            BuildSyntheticWorldTransformVsStage(), BuildSyntheticSolidColorPsStage(color));
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));
        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Plane,
            isAnimated,
            [draw],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            RenderQueue = 2000
        };
    }

    private static ShaderPreviewScene BuildSyntheticUrpDepthReaderScene(string name, float depthScale)
    {
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = true,
            Blend = false
        };
        var pass = new LegacyShaderPreviewPass(name, "UniversalForward", "UniversalForward", [], state,
            BuildSyntheticWorldTransformVsStage(), BuildSyntheticDepthSamplePsStage(depthScale));
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));
        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [draw],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal) { "_CameraDepthTexture" })
        {
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            RenderQueue = 2000
        };
    }

    private readonly record struct SyntheticSigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

    private static ShaderPreviewStage BuildSyntheticWorldTransformVsStage()
    {
        static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];
        static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];
        static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];
        static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];
        static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

        var body = new List<uint>();
        EmitSyntheticInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 8));
        EmitSyntheticInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
        EmitSyntheticInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
        EmitSyntheticInst(body, DxbcOpcode.DclTemps, 0, 2u);
        EmitSyntheticInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 0), OpCbSrc(0, 0));
        EmitSyntheticInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 1), OpCbSrc(0, 1), OpSrc(DxbcOperandType.Temp, 0));
        EmitSyntheticInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 2), OpCbSrc(0, 2), OpSrc(DxbcOperandType.Temp, 0));
        EmitSyntheticInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 3), OpCbSrc(0, 3), OpSrc(DxbcOperandType.Temp, 0));
        EmitSyntheticInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpCbSrc(0, 4));
        EmitSyntheticInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 1), OpCbSrc(0, 5), OpSrc(DxbcOperandType.Temp, 1));
        EmitSyntheticInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 2), OpCbSrc(0, 6), OpSrc(DxbcOperandType.Temp, 1));
        EmitSyntheticInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 3), OpCbSrc(0, 7), OpSrc(DxbcOperandType.Temp, 1));
        EmitSyntheticInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1));
        EmitSyntheticInst(body, DxbcOpcode.Ret, 0);

        byte[] bytecode = AssembleSyntheticDxbc(DxbcShaderStage.Vertex, 5, 0,
            [new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)],
            [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
            body);
        return new ShaderPreviewStage(
            bytecode,
            [
                new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
                [
                    new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                    new("unity_MatrixVP", 0, 4, 4, true, 1, 64)
                ])
            ],
            []);
    }

    private static ShaderPreviewStage BuildSyntheticSolidColorPsStage(NumericsVector4 color)
    {
        static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];
        static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];
        static uint FloatBits(float f) => BitConverter.SingleToUInt32Bits(f);

        var body = new List<uint>();
        EmitSyntheticInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
        EmitSyntheticInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF),
            OpImm4(FloatBits(color.X), FloatBits(color.Y), FloatBits(color.Z), FloatBits(color.W)));
        EmitSyntheticInst(body, DxbcOpcode.Ret, 0);

        byte[] bytecode = AssembleSyntheticDxbc(DxbcShaderStage.Pixel, 5, 0,
            [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
            [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
            body);
        return new ShaderPreviewStage(bytecode, [], []);
    }

    private static ShaderPreviewStage BuildSyntheticDepthSamplePsStage(float depthScale)
    {
        static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];
        static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];
        static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];
        static uint[] OpSimple(DxbcOperandType type, uint reg) =>
            [1u | ((uint)type << 12) | (1u << 20), reg];
        static uint[] OpImm1(uint value) =>
            [1u | ((uint)DxbcOperandType.Immediate32 << 12), value];
        static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];
        static uint FloatBits(float f) => BitConverter.SingleToUInt32Bits(f);

        uint scaleBits = FloatBits(depthScale);
        var body = new List<uint>();
        EmitSyntheticInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
        EmitSyntheticInst(body, DxbcOpcode.DclSampler, 0u, OpSimple(DxbcOperandType.Sampler, 0));
        EmitSyntheticInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
        EmitSyntheticInst(body, DxbcOpcode.DclTemps, 0, 2u);
        EmitSyntheticInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 0, 0xF),
            OpImm4(FloatBits(0.5f), FloatBits(0.5f), 0u, 0u));
        EmitSyntheticInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 1, 0xF),
            OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
        EmitSyntheticInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Temp, 1, 0xF),
            OpSrc(DxbcOperandType.Temp, 1), OpImm4(scaleBits, scaleBits, scaleBits, scaleBits));
        EmitSyntheticInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x1),
            OpSrcSelect(DxbcOperandType.Temp, 1, 0));
        EmitSyntheticInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x2), OpImm1(FloatBits(0.25f)));
        EmitSyntheticInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x4), OpImm1(FloatBits(0.5f)));
        EmitSyntheticInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f)));
        EmitSyntheticInst(body, DxbcOpcode.Ret, 0);

        byte[] bytecode = AssembleSyntheticDxbc(DxbcShaderStage.Pixel, 5, 0,
            [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
            [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
            body);
        return new ShaderPreviewStage(
            bytecode,
            [],
            [new ShaderPreviewTextureBinding("_CameraDepthTexture", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
    }

    private static void EmitSyntheticInst(List<uint> body, uint opcode, uint controls, params object[] parts)
    {
        var words = new List<uint> { 0u };
        foreach (var p in parts)
        {
            if (p is uint u) words.Add(u);
            else if (p is uint[] arr) words.AddRange(arr);
        }
        words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
        body.AddRange(words);
    }

    private static byte[] AssembleSyntheticDxbc(
        DxbcShaderStage stage,
        int major,
        int minor,
        List<SyntheticSigSpec> inputs,
        List<SyntheticSigSpec> outputs,
        List<uint> body)
    {
        static byte[] BuildSig(List<SyntheticSigSpec> specs)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                data[pos + 21] = specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }

        var chunks = new List<(string FourCc, byte[] Payload)>();
        if (inputs.Count > 0) chunks.Add(("ISGN", BuildSig(inputs)));
        if (outputs.Count > 0) chunks.Add(("OSGN", BuildSig(outputs)));

        var shex = new byte[(2 + body.Count) * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
        BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
        for (int i = 0; i < body.Count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
        chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

        int headerSize = 32 + chunks.Count * 4;
        int totalSize = headerSize + chunks.Sum(static c => 8 + c.Payload.Length);
        var result = new byte[totalSize];
        Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

        int cursor = headerSize;
        for (int i = 0; i < chunks.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
            Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
            chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
            cursor += 8 + chunks[i].Payload.Length;
        }
        UrpRenderPipelineProvider.ComputeDxbcChecksum(result, result.AsSpan(4, 16));
        return result;
    }

    private sealed record SyntheticPassDef(
        string passName,
        string mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] vertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] pixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, passName, mode, "", [0], [0])
    {
        public string Mode { get; } = mode;
        public (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants { get; } = vertexVariants;
        public (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants { get; } = pixelVariants;
        public ShaderPreviewState State { get; init; } = new();
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        ShaderPreviewSubShader[] subShaders,
        Dictionary<string, NumericsVector4> values) : ShaderPreviewReader
    {
        public override string Name => name;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders => subShaders;
        public override IReadOnlyDictionary<string, NumericsVector4> Values => values;
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef def) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(static v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(static p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> passValues)
        {
            var def = (SyntheticPassDef)pass;
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var merged = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.Name, def.Mode, merged, def.State, vMatch.Stage, pMatch.Stage);
        }
    }

    private static byte[] BuildMinimalSubroutineComputeDxbc()
    {
        // Minimal SM5.0 CS exercising dcl_temps, dcl_thread_group, dcl_uav_raw u0, call l0, callc_nz r0.x l0, ret, label l0, add, ret.
        static uint EncOp(uint op, uint len, uint extra = 0) => (op & 0x7FFu) | ((len & 0x7Fu) << 24) | extra;
        uint lblOp = ((uint)DxbcOperandType.Label << 12) | (1u << 20);
        uint uavDeclOp = ((uint)DxbcOperandType.UnorderedAccessView << 12) | (1u << 20);
        uint uavDstX = 0x00100012u | ((uint)DxbcOperandType.UnorderedAccessView << 12);
        var ins = new List<uint>
        {
            0x00050050u, // cs_5_0
            0u,          // placeholder total DWORD count
            EncOp(DxbcOpcode.DclTemps, 2u), 2u,
            EncOp(DxbcOpcode.DclThreadGroup, 4u), 1u, 1u, 1u,
            EncOp(DxbcOpcode.DclUavRaw, 3u), uavDeclOp, 0u,
            // mov r0.x, l(1.0)
            EncOp(DxbcOpcode.Mov, 5u), 0x00100012u, 0u, 0x00004001u, 0x3F800000u,
            // call l0
            EncOp(DxbcOpcode.Call, 3u), lblOp, 0u,
            // callc_nz r0.x, l0 (non-zero test bit 18)
            EncOp(DxbcOpcode.CallC, 5u, 1u << 18), 0x0010000Au, 0u, lblOp, 0u,
            // store_raw u0.x, l(0), r0.x
            EncOp(DxbcOpcode.StoreRaw, 7u), uavDstX, 0u, 0x00004001u, 0u, 0x0010000Au, 0u,
            // ret
            EncOp(DxbcOpcode.Ret, 1u),
            // label l0
            EncOp(DxbcOpcode.Label, 3u), lblOp, 0u,
            // add r0.x, r0.x, l(2.0)
            EncOp(DxbcOpcode.Add, 7u), 0x00100012u, 0u, 0x0010000Au, 0u, 0x00004001u, 0x40000000u,
            // ret
            EncOp(DxbcOpcode.Ret, 1u)
        };
        ins[1] = (uint)ins.Count;
        int shexByteLen = ins.Count * 4;
        int totalSize = 36 + 8 + shexByteLen;
        var container = new List<uint>(totalSize / 4)
        {
            0x43425844u, 0u, 0u, 0u, 0u, 1u, (uint)totalSize, 1u, 36u,
            0x58454853u, (uint)shexByteLen
        };
        container.AddRange(ins);
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(container)).ToArray();
    }

    private static void AssertValidSpirV(byte[] spirv, uint expectedExecutionModel)
    {
        Assert.True(spirv.Length >= 20 && (spirv.Length & 3) == 0, $"Invalid SPIR-V byte length: {spirv.Length}");
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        Assert.Equal(0x07230203u, words[0]);
        uint idBound = words[3];
        Assert.True(idBound > 1u, $"Invalid SPIR-V ID bound: {idBound}");
        bool foundEp = false;
        int idx = 5;
        while (idx < words.Length)
        {
            uint wc = words[idx] >> 16;
            uint op = words[idx] & 0xFFFFu;
            Assert.True(wc >= 1 && idx + (int)wc <= words.Length, $"Corrupt SPIR-V instruction at word {idx}.");
            if (op == 15u && wc >= 4 && words[idx + 1] == expectedExecutionModel)
            {
                foundEp = true;
            }
            if (op == 248u && wc == 2) // OpLabel result id must be strictly < idBound
            {
                Assert.True(words[idx + 1] > 0 && words[idx + 1] < idBound,
                    $"SPIR-V OpLabel id {words[idx + 1]} out of bound {idBound}.");
            }
            idx += (int)wc;
        }
        Assert.True(foundEp, $"Expected SPIR-V OpEntryPoint with execution model {expectedExecutionModel}.");
    }

    private static void AssertContainsSpirVOpcode(byte[] spirv, uint expectedOpcode)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        int idx = 5;
        while (idx < words.Length)
        {
            uint wc = words[idx] >> 16;
            uint op = words[idx] & 0xFFFFu;
            if (op == expectedOpcode) return;
            idx += (int)wc;
        }
        Assert.Fail($"Expected SPIR-V module to contain opcode {expectedOpcode}.");
    }

    private static void AssertContainsSpirVString(byte[] spirv, string text)
    {
        byte[] needle = System.Text.Encoding.ASCII.GetBytes(text);
        Assert.True(spirv.AsSpan().IndexOf(needle) >= 0, $"Expected SPIR-V module to contain '{text}'.");
    }

    private static void AssertDoesNotContainSpirVString(byte[] spirv, string text)
    {
        byte[] needle = System.Text.Encoding.ASCII.GetBytes(text);
        Assert.True(spirv.AsSpan().IndexOf(needle) < 0, $"Did not expect SPIR-V module to contain '{text}'.");
    }

    private void VerifyVulkanShaderModuleCompilesIfAvailable(byte[] spirv)
    {
        EnsureVulkanAvailable();
        using var ctx = VulkanContext.Create(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software));
        ulong module = ctx.CreateShaderModule(spirv);
        try
        {
            Assert.NotEqual(0UL, module);
        }
        finally
        {
            ctx.DestroyShaderModule(module);
        }
    }
}
