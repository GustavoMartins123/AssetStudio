using System;
using System.Runtime.CompilerServices;
using AssetStudio;
using AssetStudio.Analysis;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExternalStreamedResourceCoverageTests
    {
        [Fact]
        public void Texture3DStreamingInfo_UsesCanonicalExternalResourceReader()
        {
            var payload = new byte[] { 0x13, 0x37, 0x42, 0x99 };
            var texture = (Texture3D)RuntimeHelpers.GetUninitializedObject(typeof(Texture3D));
            texture.m_StreamData = new StreamingInfo
            {
                path = "sharedassets0.assets.resS",
                offset = 128,
                size = (uint)payload.Length
            };
            texture.image_data = new ResourceReader(payload);

            var serializedFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));

            Assert.True(PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(ClassIDType.Texture3D));
            Assert.True(
                PortableBuildSnapshotBuilder.TryGetExternalStreamedResource(
                    serializedFile,
                    texture,
                    out var resourceReader));
            Assert.NotNull(resourceReader);
            Assert.Equal(payload, resourceReader!.GetData());
        }

        [Fact]
        public void CanonicalExternalResourceCoverage_ContainsParserBackedStreamedTypes()
        {
            var streamedTypes = new[]
            {
                ClassIDType.Texture2D,
                ClassIDType.Texture2DArray,
                ClassIDType.Texture3D,
                ClassIDType.Cubemap,
                ClassIDType.AudioClip,
                ClassIDType.VideoClip,
                ClassIDType.Mesh
            };

            Assert.All(
                streamedTypes,
                type => Assert.True(
                    PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(type),
                    $"Expected {type} to be covered by the external streamed-resource predicate."));

            // AnimationClip's StreamingInfo is specific to Tuanjie ACL payloads,
            // which are not represented by ResourceReader in this snapshot path.
            Assert.True(
                PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(ClassIDType.AnimationClip));
        }
    }
}
