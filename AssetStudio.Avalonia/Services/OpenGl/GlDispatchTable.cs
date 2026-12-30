using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal unsafe class GlSyncCommands
{
    internal readonly delegate* unmanaged<uint, uint, nint> FenceSync;
    internal readonly delegate* unmanaged<nint, uint, ulong, void> WaitSync;
    internal readonly delegate* unmanaged<nint, void> DeleteSync;
    internal readonly delegate* unmanaged<void> Flush;

    internal GlSyncCommands(Func<string, nint> getProcAddress)
    {
        ArgumentNullException.ThrowIfNull(getProcAddress);
        FenceSync = (delegate* unmanaged<uint, uint, nint>)getProcAddress("glFenceSync");
        WaitSync = (delegate* unmanaged<nint, uint, ulong, void>)getProcAddress("glWaitSync");
        DeleteSync = (delegate* unmanaged<nint, void>)getProcAddress("glDeleteSync");
        Flush = (delegate* unmanaged<void>)getProcAddress("glFlush");
        if (FenceSync == null || WaitSync == null || DeleteSync == null || Flush == null)
            throw new PlatformNotSupportedException("The OpenGL context does not support GPU fences.");
    }
}

/// <summary>
/// Per-context OpenGL function pointer table loaded via eglGetProcAddress / glXGetProcAddress / dlsym.
/// Completely isolated from OpenTK's global static GL bindings used by Avalonia's MeshPreviewControl.
/// </summary>
internal sealed unsafe class GlDispatchTable : GlSyncCommands
{
    // Error & info constants
    internal const uint GL_NO_ERROR = 0;
    internal const uint GL_OUT_OF_MEMORY = 0x0505;
    internal const uint GL_SYNC_GPU_COMMANDS_COMPLETE = 0x9117;
    internal const uint GL_SYNC_FLUSH_COMMANDS_BIT = 0x00000001;
    internal const uint GL_ALREADY_SIGNALED = 0x911A;
    internal const uint GL_TIMEOUT_EXPIRED = 0x911B;
    internal const uint GL_CONDITION_SATISFIED = 0x911C;
    internal const uint GL_WAIT_FAILED = 0x911D;
    internal const uint GL_GPU_MEMORY_INFO_DEDICATED_VIDMEM_NVX = 0x9047;
    internal const uint GL_GPU_MEMORY_INFO_TOTAL_AVAILABLE_MEMORY_NVX = 0x9048;
    internal const uint GL_GPU_MEMORY_INFO_CURRENT_AVAILABLE_VIDMEM_NVX = 0x9049;
    internal const uint GL_GPU_MEMORY_INFO_EVICTED_MEMORY_NVX = 0x904B;
    internal const uint GL_VBO_FREE_MEMORY_ATI = 0x87FB;
    internal const uint GL_TEXTURE_FREE_MEMORY_ATI = 0x87FC;
    internal const uint GL_RENDERBUFFER_FREE_MEMORY_ATI = 0x87FD;
    internal const uint GL_PROGRAM_BINARY_RETRIEVABLE_HINT = 0x8257;
    internal const uint GL_PROGRAM_BINARY_LENGTH = 0x8741;
    internal const uint GL_NUM_PROGRAM_BINARY_FORMATS = 0x87FE;
    internal const uint GL_PROGRAM_BINARY_FORMATS = 0x87FF;
    internal const uint GL_VENDOR = 0x1F00;
    internal const uint GL_RENDERER = 0x1F01;
    internal const uint GL_VERSION = 0x1F02;
    internal const uint GL_EXTENSIONS = 0x1F03;
    internal const uint GL_SHADING_LANGUAGE_VERSION = 0x8B8C;
    internal const uint GL_MAJOR_VERSION = 0x821B;
    internal const uint GL_MINOR_VERSION = 0x821C;
    internal const uint GL_NUM_EXTENSIONS = 0x821D;
    internal const uint GL_MAX_TEXTURE_SIZE = 0x0D33;
    internal const uint GL_MAX_SAMPLES = 0x8D57;
    internal const uint GL_MAX_COLOR_TEXTURE_SAMPLES = 0x910E;
    internal const uint GL_MAX_DEPTH_TEXTURE_SAMPLES = 0x910F;
    internal const uint GL_MAX_TEXTURE_MAX_ANISOTROPY = 0x84FF;
    internal const uint GL_MAX_FRAGMENT_SHADER_STORAGE_BLOCKS = 0x90DA;
    internal const uint GL_MAX_TEXTURE_IMAGE_UNITS = 0x8872;
    internal const uint GL_MAX_VERTEX_TEXTURE_IMAGE_UNITS = 0x8B4C;
    internal const uint GL_MAX_GEOMETRY_TEXTURE_IMAGE_UNITS = 0x8C29;
    internal const uint GL_MAX_TESS_CONTROL_TEXTURE_IMAGE_UNITS = 0x8E81;
    internal const uint GL_MAX_TESS_EVALUATION_TEXTURE_IMAGE_UNITS = 0x8E82;
    internal const uint GL_MAX_COMBINED_TEXTURE_IMAGE_UNITS = 0x8B4D;
    internal const uint GL_SAMPLES = 0x80A9;
    internal const uint GL_NUM_SAMPLE_COUNTS = 0x9380;
    internal const uint GL_UNIFORM_BUFFER_OFFSET_ALIGNMENT = 0x8A34;

    // Pixel store
    internal const uint GL_PIXEL_UNPACK_BUFFER = 0x88EC;
    internal const uint GL_PIXEL_UNPACK_BUFFER_BINDING = 0x88EF;
    internal const uint GL_UNPACK_SWAP_BYTES = 0x0CF0;
    internal const uint GL_UNPACK_ROW_LENGTH = 0x0CF2;
    internal const uint GL_UNPACK_SKIP_ROWS = 0x0CF3;
    internal const uint GL_UNPACK_SKIP_PIXELS = 0x0CF4;
    internal const uint GL_UNPACK_SKIP_IMAGES = 0x806D;
    internal const uint GL_UNPACK_ALIGNMENT = 0x0CF5;
    internal const uint GL_PACK_ALIGNMENT = 0x0D05;
    internal const uint GL_UNPACK_IMAGE_HEIGHT = 0x806E;

    // Clear masks & buffers
    internal const uint GL_DEPTH_BUFFER_BIT = 0x00000100;
    internal const uint GL_STENCIL_BUFFER_BIT = 0x00000400;
    internal const uint GL_COLOR_BUFFER_BIT = 0x00004000;
    internal const uint GL_COLOR = 0x1800;
    internal const uint GL_DEPTH = 0x1801;
    internal const uint GL_STENCIL = 0x1802;
    internal const uint GL_DEPTH_STENCIL = 0x84F9;

    // Capabilities & rasterizer state
    internal const uint GL_CULL_FACE = 0x0B44;
    internal const uint GL_DEPTH_TEST = 0x0B71;
    internal const uint GL_STENCIL_TEST = 0x0B90;
    internal const uint GL_BLEND = 0x0BE2;
    internal const uint GL_SCISSOR_TEST = 0x0C11;
    internal const uint GL_POLYGON_OFFSET_FILL = 0x8037;
    internal const uint GL_DEPTH_CLAMP = 0x864F;
    internal const uint GL_MULTISAMPLE = 0x809D;
    internal const uint GL_SAMPLE_ALPHA_TO_COVERAGE = 0x809E;
    internal const uint GL_TEXTURE_CUBE_MAP_SEAMLESS = 0x884F;
    internal const uint GL_FRONT = 0x0404;
    internal const uint GL_BACK = 0x0405;
    internal const uint GL_FRONT_AND_BACK = 0x0408;
    internal const uint GL_CW = 0x0900;
    internal const uint GL_CCW = 0x0901;
    internal const uint GL_FILL = 0x1B02;
    internal const uint GL_LOWER_LEFT = 0x8CA1;
    internal const uint GL_UPPER_LEFT = 0x8CA2;
    internal const uint GL_NEGATIVE_ONE_TO_ONE = 0x935E;
    internal const uint GL_ZERO_TO_ONE = 0x935F;

    // Comparison functions
    internal const uint GL_NEVER = 0x0200;
    internal const uint GL_LESS = 0x0201;
    internal const uint GL_EQUAL = 0x0202;
    internal const uint GL_LEQUAL = 0x0203;
    internal const uint GL_GREATER = 0x0204;
    internal const uint GL_NOTEQUAL = 0x0205;
    internal const uint GL_GEQUAL = 0x0206;
    internal const uint GL_ALWAYS = 0x0207;

    // Stencil operations
    internal const uint GL_KEEP = 0x1E00;
    internal const uint GL_REPLACE = 0x1E01;
    internal const uint GL_INCR = 0x1E02;
    internal const uint GL_DECR = 0x1E03;
    internal const uint GL_INVERT = 0x150A;
    internal const uint GL_INCR_WRAP = 0x8507;
    internal const uint GL_DECR_WRAP = 0x8508;

    // Blend factors & equations
    internal const uint GL_ZERO = 0;
    internal const uint GL_ONE = 1;
    internal const uint GL_SRC_COLOR = 0x0300;
    internal const uint GL_ONE_MINUS_SRC_COLOR = 0x0301;
    internal const uint GL_SRC_ALPHA = 0x0302;
    internal const uint GL_ONE_MINUS_SRC_ALPHA = 0x0303;
    internal const uint GL_DST_ALPHA = 0x0304;
    internal const uint GL_ONE_MINUS_DST_ALPHA = 0x0305;
    internal const uint GL_DST_COLOR = 0x0306;
    internal const uint GL_ONE_MINUS_DST_COLOR = 0x0307;
    internal const uint GL_SRC_ALPHA_SATURATE = 0x0308;
    internal const uint GL_FUNC_ADD = 0x8006;
    internal const uint GL_MIN = 0x8007;
    internal const uint GL_MAX = 0x8008;
    internal const uint GL_FUNC_SUBTRACT = 0x800A;
    internal const uint GL_FUNC_REVERSE_SUBTRACT = 0x800B;

    // Primitive topologies
    internal const uint GL_POINTS = 0x0000;
    internal const uint GL_TRIANGLES = 0x0004;
    internal const uint GL_PATCHES = 0x000E;
    internal const uint GL_PATCH_VERTICES = 0x8E72;

    // Data types
    internal const uint GL_UNSIGNED_BYTE = 0x1401;
    internal const uint GL_UNSIGNED_SHORT = 0x1403;
    internal const uint GL_INT = 0x1404;
    internal const uint GL_UNSIGNED_INT = 0x1405;
    internal const uint GL_FLOAT = 0x1406;
    internal const uint GL_HALF_FLOAT = 0x140B;
    internal const uint GL_UNSIGNED_SHORT_5_6_5 = 0x8363;
    internal const uint GL_UNSIGNED_SHORT_4_4_4_4_REV = 0x8365;
    internal const uint GL_UNSIGNED_INT_24_8 = 0x84FA;

    // Buffer targets & usage
    internal const uint GL_ARRAY_BUFFER = 0x8892;
    internal const uint GL_ELEMENT_ARRAY_BUFFER = 0x8893;
    internal const uint GL_UNIFORM_BUFFER = 0x8A11;
    internal const uint GL_TEXTURE_BUFFER = 0x8C2A;
    internal const uint GL_COPY_READ_BUFFER = 0x8F36;
    internal const uint GL_COPY_WRITE_BUFFER = 0x8F37;
    internal const uint GL_DRAW_INDIRECT_BUFFER = 0x8F3F;
    internal const uint GL_SHADER_STORAGE_BUFFER = 0x90D2;
    internal const uint GL_ATOMIC_COUNTER_BUFFER = 0x92C0;
    internal const uint GL_STATIC_DRAW = 0x88E4;
    internal const uint GL_DYNAMIC_DRAW = 0x88E8;
    internal const uint GL_DYNAMIC_COPY = 0x88EA;
    internal const uint GL_MAP_WRITE_BIT = 0x0002;
    internal const uint GL_MAP_INVALIDATE_BUFFER_BIT = 0x0008;
    internal const uint GL_MAP_UNSYNCHRONIZED_BIT = 0x0020;

    // Textures & formats
    internal const uint GL_TEXTURE0 = 0x84C0;
    internal const uint GL_TEXTURE_2D = 0x0DE1;
    internal const uint GL_TEXTURE_3D = 0x806F;
    internal const uint GL_TEXTURE_CUBE_MAP = 0x8513;
    internal const uint GL_TEXTURE_CUBE_MAP_POSITIVE_X = 0x8515;
    internal const uint GL_TEXTURE_CUBE_MAP_ARRAY = 0x9009;
    internal const uint GL_TEXTURE_2D_ARRAY = 0x8C1A;
    internal const uint GL_TEXTURE_2D_MULTISAMPLE = 0x9100;

    internal const uint GL_DEPTH_COMPONENT = 0x1902;
    internal const uint GL_RED = 0x1903;
    internal const uint GL_RGB = 0x1907;
    internal const uint GL_RGBA = 0x1908;
    internal const uint GL_BGRA = 0x80E1;
    internal const uint GL_RG = 0x8227;
    internal const uint GL_RED_INTEGER = 0x8D94;

    internal const uint GL_R8 = 0x8229;
    internal const uint GL_R16 = 0x822A;
    internal const uint GL_RG8 = 0x822B;
    internal const uint GL_R16F = 0x822D;
    internal const uint GL_R32F = 0x822E;
    internal const uint GL_RG16F = 0x822F;
    internal const uint GL_R8UI = 0x8232;
    internal const uint GL_R32UI = 0x8236;
    internal const uint GL_RGB565 = 0x8D62;
    internal const uint GL_RGBA4 = 0x8056;
    internal const uint GL_RGBA8 = 0x8058;
    internal const uint GL_SRGB8_ALPHA8 = 0x8C43;
    internal const uint GL_FRAMEBUFFER_SRGB = 0x8DB9;
    internal const uint GL_RGBA16F = 0x881A;
    internal const uint GL_R11F_G11F_B10F = 0x8C3A;
    internal const uint GL_UNSIGNED_INT_10F_11F_11F_REV = 0x8C3B;
    internal const uint GL_RGBA32F = 0x8814;
    internal const uint GL_DEPTH_COMPONENT32F = 0x8CAC;
    internal const uint GL_DEPTH24_STENCIL8 = 0x88F0;

    internal const uint GL_COMPRESSED_RGBA_S3TC_DXT1_EXT = 0x83F1;
    internal const uint GL_COMPRESSED_RGBA_S3TC_DXT3_EXT = 0x83F2;
    internal const uint GL_COMPRESSED_RGBA_S3TC_DXT5_EXT = 0x83F3;
    internal const uint GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT1_EXT = 0x8C4D;
    internal const uint GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT3_EXT = 0x8C4E;
    internal const uint GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT5_EXT = 0x8C4F;
    internal const uint GL_COMPRESSED_RED_RGTC1 = 0x8DBB;
    internal const uint GL_COMPRESSED_RG_RGTC2 = 0x8DBD;
    internal const uint GL_COMPRESSED_RGBA_BPTC_UNORM = 0x8E8C;
    internal const uint GL_COMPRESSED_SRGB_ALPHA_BPTC_UNORM = 0x8E8D;
    internal const uint GL_COMPRESSED_RGB_BPTC_UNSIGNED_FLOAT = 0x8E8F;
    internal const uint GL_COMPRESSED_R11_EAC = 0x9270;
    internal const uint GL_COMPRESSED_SIGNED_R11_EAC = 0x9271;
    internal const uint GL_COMPRESSED_RG11_EAC = 0x9272;
    internal const uint GL_COMPRESSED_SIGNED_RG11_EAC = 0x9273;
    internal const uint GL_COMPRESSED_RGB8_ETC2 = 0x9274;
    internal const uint GL_COMPRESSED_SRGB8_ETC2 = 0x9275;
    internal const uint GL_COMPRESSED_RGB8_PUNCHTHROUGH_ALPHA1_ETC2 = 0x9276;
    internal const uint GL_COMPRESSED_SRGB8_PUNCHTHROUGH_ALPHA1_ETC2 = 0x9277;
    internal const uint GL_COMPRESSED_RGBA8_ETC2_EAC = 0x9278;
    internal const uint GL_COMPRESSED_SRGB8_ALPHA8_ETC2_EAC = 0x9279;
    internal const uint GL_COMPRESSED_RGBA_ASTC_4x4_KHR = 0x93B0;
    internal const uint GL_COMPRESSED_RGBA_ASTC_5x5_KHR = 0x93B2;
    internal const uint GL_COMPRESSED_RGBA_ASTC_6x6_KHR = 0x93B4;
    internal const uint GL_COMPRESSED_RGBA_ASTC_8x8_KHR = 0x93B7;
    internal const uint GL_COMPRESSED_RGBA_ASTC_10x10_KHR = 0x93BB;
    internal const uint GL_COMPRESSED_RGBA_ASTC_12x12_KHR = 0x93BD;
    internal const uint GL_COMPRESSED_SRGB8_ALPHA8_ASTC_4x4_KHR = 0x93D0;
    internal const uint GL_COMPRESSED_SRGB8_ALPHA8_ASTC_5x5_KHR = 0x93D2;
    internal const uint GL_COMPRESSED_SRGB8_ALPHA8_ASTC_6x6_KHR = 0x93D4;
    internal const uint GL_COMPRESSED_SRGB8_ALPHA8_ASTC_8x8_KHR = 0x93D7;
    internal const uint GL_COMPRESSED_SRGB8_ALPHA8_ASTC_10x10_KHR = 0x93DB;
    internal const uint GL_COMPRESSED_SRGB8_ALPHA8_ASTC_12x12_KHR = 0x93DD;

    // Texture & sampler parameters
    internal const uint GL_TEXTURE_MAG_FILTER = 0x2800;
    internal const uint GL_TEXTURE_MIN_FILTER = 0x2801;
    internal const uint GL_TEXTURE_WRAP_S = 0x2802;
    internal const uint GL_TEXTURE_WRAP_T = 0x2803;
    internal const uint GL_TEXTURE_WRAP_R = 0x8072;
    internal const uint GL_TEXTURE_MIN_LOD = 0x813A;
    internal const uint GL_TEXTURE_MAX_LOD = 0x813B;
    internal const uint GL_TEXTURE_BASE_LEVEL = 0x813C;
    internal const uint GL_TEXTURE_MAX_LEVEL = 0x813D;
    internal const uint GL_TEXTURE_MAX_ANISOTROPY = 0x84FE;
    internal const uint GL_TEXTURE_LOD_BIAS = 0x8501;
    internal const uint GL_TEXTURE_COMPARE_MODE = 0x884C;
    internal const uint GL_TEXTURE_COMPARE_FUNC = 0x884D;
    internal const uint GL_COMPARE_REF_TO_TEXTURE = 0x884E;
    internal const uint GL_TEXTURE_SWIZZLE_RGBA = 0x8E46;
    internal const uint GL_NEAREST = 0x2600;
    internal const uint GL_LINEAR = 0x2601;
    internal const uint GL_NEAREST_MIPMAP_NEAREST = 0x2700;
    internal const uint GL_LINEAR_MIPMAP_NEAREST = 0x2701;
    internal const uint GL_NEAREST_MIPMAP_LINEAR = 0x2702;
    internal const uint GL_LINEAR_MIPMAP_LINEAR = 0x2703;
    internal const uint GL_REPEAT = 0x2901;
    internal const uint GL_CLAMP_TO_EDGE = 0x812F;
    internal const uint GL_MIRRORED_REPEAT = 0x8370;
    internal const uint GL_MIRROR_CLAMP_TO_EDGE = 0x8743;

    // Framebuffers
    internal const uint GL_NONE = 0;
    internal const uint GL_READ_FRAMEBUFFER = 0x8CA8;
    internal const uint GL_DRAW_FRAMEBUFFER = 0x8CA9;
    internal const uint GL_FRAMEBUFFER_COMPLETE = 0x8CD5;
    internal const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
    internal const uint GL_COLOR_ATTACHMENT1 = 0x8CE1;
    internal const uint GL_MAX_COLOR_ATTACHMENTS = 0x8CDF;
    internal const uint GL_DEPTH_ATTACHMENT = 0x8D00;
    internal const uint GL_DEPTH_STENCIL_ATTACHMENT = 0x821A;
    internal const uint GL_FRAMEBUFFER = 0x8D40;

    // Shaders & programs
    internal const uint GL_FRAGMENT_SHADER = 0x8B30;
    internal const uint GL_VERTEX_SHADER = 0x8B31;
    internal const uint GL_GEOMETRY_SHADER = 0x8DD9;
    internal const uint GL_TESS_EVALUATION_SHADER = 0x8E87;
    internal const uint GL_TESS_CONTROL_SHADER = 0x8E88;
    internal const uint GL_COMPUTE_SHADER = 0x91B9;
    internal const uint GL_COMPILE_STATUS = 0x8B81;
    internal const uint GL_LINK_STATUS = 0x8B82;
    internal const uint GL_INFO_LOG_LENGTH = 0x8B84;
    internal const uint GL_INVALID_INDEX = 0xFFFFFFFFu;

    // Compute, images & memory barriers
    internal const uint GL_READ_ONLY = 0x88B8;
    internal const uint GL_WRITE_ONLY = 0x88B9;
    internal const uint GL_READ_WRITE = 0x88BA;
    internal const uint GL_VERTEX_ATTRIB_ARRAY_BARRIER_BIT = 0x00000001;
    internal const uint GL_ELEMENT_ARRAY_BARRIER_BIT = 0x00000002;
    internal const uint GL_UNIFORM_BARRIER_BIT = 0x00000004;
    internal const uint GL_TEXTURE_FETCH_BARRIER_BIT = 0x00000008;
    internal const uint GL_SHADER_IMAGE_ACCESS_BARRIER_BIT = 0x00000020;
    internal const uint GL_COMMAND_BARRIER_BIT = 0x00000040;
    internal const uint GL_TEXTURE_UPDATE_BARRIER_BIT = 0x00000100;
    internal const uint GL_BUFFER_UPDATE_BARRIER_BIT = 0x00000200;
    internal const uint GL_FRAMEBUFFER_BARRIER_BIT = 0x00000400;
    internal const uint GL_ATOMIC_COUNTER_BARRIER_BIT = 0x00001000;
    internal const uint GL_SHADER_STORAGE_BARRIER_BIT = 0x00002000;
    internal const uint GL_ALL_BARRIER_BITS = 0xFFFFFFFFu;
    internal const uint GL_QUERY_RESULT = 0x8866;
    internal const uint GL_QUERY_RESULT_AVAILABLE = 0x8867;
    internal const uint GL_TIMESTAMP = 0x8E28;

    // State & queries
    internal readonly delegate* unmanaged<uint> GetError;
    internal readonly delegate* unmanaged<uint, byte*> GetString;
    internal readonly delegate* unmanaged<uint, uint, byte*> GetStringi;
    internal readonly delegate* unmanaged<uint, int*, void> GetIntegerv;
    private readonly delegate* unmanaged<uint, uint, int*, void> _getIntegeri;
    internal bool SupportsIndexedQueries => _getIntegeri != null;
    internal bool SupportsStorageBlockBindings => _getProgramResourceIndex != null && _shaderStorageBlockBinding != null;
    internal readonly delegate* unmanaged<uint, uint, uint, int, int*, void> GetInternalformativ;
    internal readonly delegate* unmanaged<uint, void> Enable;
    internal readonly delegate* unmanaged<uint, void> Disable;
    internal readonly delegate* unmanaged<nint, uint, ulong, uint> ClientWaitSync;
    internal readonly delegate* unmanaged<void> Finish;
    internal readonly delegate* unmanaged<uint, int, void> PixelStorei;

    // Viewport, scissor, clip control, rasterizer, depth/stencil, blend, clear
    internal readonly delegate* unmanaged<int, int, int, int, void> Viewport;
    internal readonly delegate* unmanaged<int, int, int, int, void> Scissor;
    internal readonly delegate* unmanaged<double, double, void> DepthRange;
    internal readonly delegate* unmanaged<uint, uint, void> ClipControl;
    internal readonly delegate* unmanaged<uint, void> CullFace;
    internal readonly delegate* unmanaged<uint, void> FrontFace;
    internal readonly delegate* unmanaged<uint, uint, void> PolygonMode;
    internal readonly delegate* unmanaged<float, float, void> PolygonOffset;
    internal readonly delegate* unmanaged<uint, void> DepthFunc;
    internal readonly delegate* unmanaged<byte, void> DepthMask;
    internal readonly delegate* unmanaged<uint, uint, int, uint, void> StencilFuncSeparate;
    internal readonly delegate* unmanaged<uint, uint, uint, uint, void> StencilOpSeparate;
    internal readonly delegate* unmanaged<uint, uint, void> StencilMaskSeparate;
    internal readonly delegate* unmanaged<byte, byte, byte, byte, void> ColorMask;
    internal readonly delegate* unmanaged<uint, uint, uint, uint, void> BlendFuncSeparate;
    internal readonly delegate* unmanaged<uint, uint, void> BlendEquationSeparate;
    internal readonly delegate* unmanaged<float, float, float, float, void> ClearColor;
    internal readonly delegate* unmanaged<double, void> ClearDepth;
    internal readonly delegate* unmanaged<int, void> ClearStencil;
    internal readonly delegate* unmanaged<uint, void> Clear;
    internal readonly delegate* unmanaged<uint, uint, uint, uint, void*, void> ClearBufferData;
    internal readonly delegate* unmanaged<uint, int, float*, void> ClearBufferfv;
    internal readonly delegate* unmanaged<uint, int, uint*, void> ClearBufferuiv;
    internal readonly delegate* unmanaged<uint, int, float, int, void> ClearBufferfi;
    internal readonly delegate* unmanaged<uint, int, uint, uint, void*, void> ClearTexImage;

    // Buffers
    internal readonly delegate* unmanaged<int, uint*, void> GenBuffers;
    internal readonly delegate* unmanaged<int, uint*, void> GenQueries;
    internal readonly delegate* unmanaged<int, uint*, void> DeleteQueries;
    internal readonly delegate* unmanaged<uint, uint, void> QueryCounter;
    internal readonly delegate* unmanaged<uint, uint, ulong*, void> GetQueryObjectui64v;
    internal readonly delegate* unmanaged<int, uint*, void> DeleteBuffers;
    internal readonly delegate* unmanaged<uint, uint, void> BindBuffer;
    internal readonly delegate* unmanaged<uint, nint, void*, uint, void> BufferData;
    internal readonly delegate* unmanaged<uint, nint, nint, void*, void> BufferSubData;
    internal readonly delegate* unmanaged<uint, nint, nint, void*, void> GetBufferSubData;
    internal readonly delegate* unmanaged<uint, uint, uint, void> BindBufferBase;
    internal readonly delegate* unmanaged<uint, uint, uint, nint, nint, void> BindBufferRange;
    internal readonly delegate* unmanaged<uint, uint, nint, nint, nint, void> CopyBufferSubData;
    internal readonly delegate* unmanaged<uint, nint, nint, uint, void*> MapBufferRange;
    internal readonly delegate* unmanaged<uint, byte> UnmapBuffer;

    // Vertex Arrays
    internal readonly delegate* unmanaged<int, uint*, void> GenVertexArrays;
    internal readonly delegate* unmanaged<int, uint*, void> DeleteVertexArrays;
    internal readonly delegate* unmanaged<uint, void> BindVertexArray;
    internal readonly delegate* unmanaged<uint, void> EnableVertexAttribArray;
    internal readonly delegate* unmanaged<uint, void> DisableVertexAttribArray;
    internal readonly delegate* unmanaged<uint, int, uint, byte, int, void*, void> VertexAttribPointer;
    internal readonly delegate* unmanaged<uint, int, uint, int, void*, void> VertexAttribIPointer;
    internal readonly delegate* unmanaged<uint, uint, void> VertexAttribDivisor;
    internal readonly delegate* unmanaged<uint, float*, void> VertexAttrib4fv;
    internal readonly delegate* unmanaged<uint, int*, void> VertexAttribI4iv;
    internal readonly delegate* unmanaged<uint, uint*, void> VertexAttribI4uiv;

    // Textures & Samplers
    internal readonly delegate* unmanaged<int, uint*, void> GenTextures;
    internal readonly delegate* unmanaged<int, uint*, void> DeleteTextures;
    internal readonly delegate* unmanaged<uint, void> ActiveTexture;
    internal readonly delegate* unmanaged<uint, uint, void> BindTexture;
    internal readonly delegate* unmanaged<uint, uint, int, void> TexParameteri;
    internal readonly delegate* unmanaged<uint, uint, int*, void> TexParameteriv;
    internal readonly delegate* unmanaged<uint, uint, float, void> TexParameterf;
    internal readonly delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> TexImage2D;
    internal readonly delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> TexSubImage2D;
    internal readonly delegate* unmanaged<uint, int, uint, int, int, int, int, void*, void> CompressedTexImage2D;
    internal readonly delegate* unmanaged<uint, int, int, int, int, int, uint, int, void*, void> CompressedTexSubImage2D;
    internal readonly delegate* unmanaged<uint, int, int, int, int, int, int, uint, uint, void*, void> TexImage3D;
    internal readonly delegate* unmanaged<uint, int, int, int, int, int, int, int, uint, uint, void*, void> TexSubImage3D;
    internal readonly delegate* unmanaged<uint, int, uint, int, int, int, int, int, void*, void> CompressedTexImage3D;
    internal readonly delegate* unmanaged<uint, int, int, int, int, int, int, int, uint, int, void*, void> CompressedTexSubImage3D;
    internal readonly delegate* unmanaged<uint, int, uint, int, int, byte, void> TexImage2DMultisample;
    internal readonly delegate* unmanaged<uint, uint, uint, void> TexBuffer;
    internal readonly delegate* unmanaged<uint, uint, uint, uint, uint, uint, uint, uint, void> TextureView;
    internal readonly delegate* unmanaged<uint, void> GenerateMipmap;
    internal readonly delegate* unmanaged<uint, int, uint, uint, void*, void> GetTexImage;
    internal readonly delegate* unmanaged<uint, uint, int, int, int, int, uint, uint, int, int, int, int, int, int, int, void> CopyImageSubData;

    internal readonly delegate* unmanaged<int, uint*, void> GenSamplers;
    internal readonly delegate* unmanaged<int, uint*, void> DeleteSamplers;
    internal readonly delegate* unmanaged<uint, uint, void> BindSampler;
    internal readonly delegate* unmanaged<uint, uint, int, void> SamplerParameteri;
    internal readonly delegate* unmanaged<uint, uint, float, void> SamplerParameterf;
    internal readonly delegate* unmanaged<uint, uint, float*, void> SamplerParameterfv;

    // Framebuffers & Readback
    internal readonly delegate* unmanaged<int, uint*, void> GenFramebuffers;
    internal readonly delegate* unmanaged<int, uint*, void> DeleteFramebuffers;
    internal readonly delegate* unmanaged<uint, uint, void> BindFramebuffer;
    internal readonly delegate* unmanaged<uint, uint, uint, int, void> FramebufferTexture;
    internal readonly delegate* unmanaged<uint, uint, uint, uint, int, void> FramebufferTexture2D;
    internal readonly delegate* unmanaged<uint, uint, uint, int, int, void> FramebufferTextureLayer;
    internal readonly delegate* unmanaged<uint, uint> CheckFramebufferStatus;
    internal readonly delegate* unmanaged<int, uint*, void> DrawBuffers;
    internal readonly delegate* unmanaged<uint, void> DrawBuffer;
    internal readonly delegate* unmanaged<uint, void> ReadBuffer;
    internal readonly delegate* unmanaged<int, int, int, int, int, int, int, int, uint, uint, void> BlitFramebuffer;
    internal readonly delegate* unmanaged<int, int, int, int, uint, uint, void*, void> ReadPixels;

    // Shaders & Programs
    internal readonly delegate* unmanaged<uint, uint> CreateShader;
    internal readonly delegate* unmanaged<uint, void> DeleteShader;
    internal readonly delegate* unmanaged<uint, int, byte**, int*, void> ShaderSource;
    internal readonly delegate* unmanaged<uint, void> CompileShader;
    internal readonly delegate* unmanaged<uint, uint, int*, void> GetShaderiv;
    internal readonly delegate* unmanaged<uint, int, int*, byte*, void> GetShaderInfoLog;
    internal readonly delegate* unmanaged<uint> CreateProgram;
    internal readonly delegate* unmanaged<uint, void> DeleteProgram;
    internal readonly delegate* unmanaged<uint, uint, void> AttachShader;
    internal readonly delegate* unmanaged<uint, uint, void> DetachShader;
    internal readonly delegate* unmanaged<uint, void> LinkProgram;
    internal readonly delegate* unmanaged<uint, uint, int*, void> GetProgramiv;
    internal readonly delegate* unmanaged<uint, int, int*, byte*, void> GetProgramInfoLog;
    internal readonly delegate* unmanaged<uint, void> UseProgram;
    internal readonly delegate* unmanaged<uint, byte*, int> GetUniformLocation;
    internal readonly delegate* unmanaged<int, int, void> Uniform1i;
    internal readonly delegate* unmanaged<uint, ulong> GetTextureHandleARB;
    internal readonly delegate* unmanaged<uint, uint, ulong> GetTextureSamplerHandleARB;
    internal readonly delegate* unmanaged<ulong, void> MakeTextureHandleResidentARB;
    internal readonly delegate* unmanaged<ulong, void> MakeTextureHandleNonResidentARB;
    internal readonly delegate* unmanaged<int, ulong, void> UniformHandleui64ARB;
    internal readonly delegate* unmanaged<uint, byte*, uint> GetUniformBlockIndex;
    internal readonly delegate* unmanaged<uint, uint, uint, void> UniformBlockBinding;
    private readonly delegate* unmanaged<uint, uint, byte*, uint> _getProgramResourceIndex;
    private readonly delegate* unmanaged<uint, uint, uint, void> _shaderStorageBlockBinding;
    internal readonly delegate* unmanaged<uint, int, int*, uint*, void*, void> GetProgramBinary;
    internal readonly delegate* unmanaged<uint, uint, void*, int, void> ProgramBinary;
    internal readonly delegate* unmanaged<uint, uint, int, void> ProgramParameteri;
    internal readonly uint[] SupportedProgramBinaryFormats;
    internal readonly bool SupportsProgramBinary;

    // Draw, Tessellation & Compute
    internal readonly delegate* unmanaged<uint, int, int, void> DrawArrays;
    internal readonly delegate* unmanaged<uint, int, uint, void*, void> DrawElements;
    internal readonly delegate* unmanaged<uint, int, uint, void*, int, void> DrawElementsBaseVertex;
    internal readonly delegate* unmanaged<uint, int, uint, void*, int, void> DrawElementsInstanced;
    internal readonly delegate* unmanaged<uint, int, uint, void*, int, int, void> DrawElementsInstancedBaseVertex;
    internal readonly delegate* unmanaged<uint, int, uint, void*, int, int, uint, void> DrawElementsInstancedBaseVertexBaseInstance;
    internal readonly delegate* unmanaged<uint, int, void> PatchParameteri;
    internal readonly delegate* unmanaged<uint, uint, uint, void> DispatchCompute;
    internal readonly delegate* unmanaged<uint, uint, int, byte, int, uint, uint, void> BindImageTexture;
    internal readonly delegate* unmanaged<uint, void> MemoryBarrier;

    internal GlDispatchTable(Func<string, nint> getProcAddress) : base(getProcAddress)
    {
        nint LoadRequired(string name)
        {
            nint ptr = getProcAddress(name);
            if (ptr == 0)
            {
                throw new InvalidOperationException($"OpenGL entry point '{name}' could not be resolved.");
            }
            return ptr;
        }

        nint LoadOptional(string name) => getProcAddress(name);

        GetError = (delegate* unmanaged<uint>)LoadRequired("glGetError");
        GetString = (delegate* unmanaged<uint, byte*>)LoadRequired("glGetString");
        GetStringi = (delegate* unmanaged<uint, uint, byte*>)LoadRequired("glGetStringi");
        GetIntegerv = (delegate* unmanaged<uint, int*, void>)LoadRequired("glGetIntegerv");
        _getIntegeri = (delegate* unmanaged<uint, uint, int*, void>)LoadOptional("glGetIntegeri_v");
        GetInternalformativ = (delegate* unmanaged<uint, uint, uint, int, int*, void>)LoadOptional("glGetInternalformativ");
        Enable = (delegate* unmanaged<uint, void>)LoadRequired("glEnable");
        Disable = (delegate* unmanaged<uint, void>)LoadRequired("glDisable");
        ClientWaitSync = (delegate* unmanaged<nint, uint, ulong, uint>)LoadRequired("glClientWaitSync");
        Finish = (delegate* unmanaged<void>)LoadRequired("glFinish");
        PixelStorei = (delegate* unmanaged<uint, int, void>)LoadRequired("glPixelStorei");

        Viewport = (delegate* unmanaged<int, int, int, int, void>)LoadRequired("glViewport");
        Scissor = (delegate* unmanaged<int, int, int, int, void>)LoadRequired("glScissor");
        DepthRange = (delegate* unmanaged<double, double, void>)LoadRequired("glDepthRange");
        ClipControl = (delegate* unmanaged<uint, uint, void>)LoadOptional("glClipControl");
        CullFace = (delegate* unmanaged<uint, void>)LoadRequired("glCullFace");
        FrontFace = (delegate* unmanaged<uint, void>)LoadRequired("glFrontFace");
        PolygonMode = (delegate* unmanaged<uint, uint, void>)LoadRequired("glPolygonMode");
        PolygonOffset = (delegate* unmanaged<float, float, void>)LoadRequired("glPolygonOffset");
        DepthFunc = (delegate* unmanaged<uint, void>)LoadRequired("glDepthFunc");
        DepthMask = (delegate* unmanaged<byte, void>)LoadRequired("glDepthMask");
        StencilFuncSeparate = (delegate* unmanaged<uint, uint, int, uint, void>)LoadRequired("glStencilFuncSeparate");
        StencilOpSeparate = (delegate* unmanaged<uint, uint, uint, uint, void>)LoadRequired("glStencilOpSeparate");
        StencilMaskSeparate = (delegate* unmanaged<uint, uint, void>)LoadRequired("glStencilMaskSeparate");
        ColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)LoadRequired("glColorMask");
        BlendFuncSeparate = (delegate* unmanaged<uint, uint, uint, uint, void>)LoadRequired("glBlendFuncSeparate");
        BlendEquationSeparate = (delegate* unmanaged<uint, uint, void>)LoadRequired("glBlendEquationSeparate");
        ClearColor = (delegate* unmanaged<float, float, float, float, void>)LoadRequired("glClearColor");
        ClearDepth = (delegate* unmanaged<double, void>)LoadRequired("glClearDepth");
        ClearStencil = (delegate* unmanaged<int, void>)LoadRequired("glClearStencil");
        Clear = (delegate* unmanaged<uint, void>)LoadRequired("glClear");
        ClearBufferData = (delegate* unmanaged<uint, uint, uint, uint, void*, void>)LoadOptional("glClearBufferData");
        ClearBufferfv = (delegate* unmanaged<uint, int, float*, void>)LoadRequired("glClearBufferfv");
        ClearBufferuiv = (delegate* unmanaged<uint, int, uint*, void>)LoadRequired("glClearBufferuiv");
        ClearBufferfi = (delegate* unmanaged<uint, int, float, int, void>)LoadRequired("glClearBufferfi");
        ClearTexImage = (delegate* unmanaged<uint, int, uint, uint, void*, void>)LoadOptional("glClearTexImage");

        GenBuffers = (delegate* unmanaged<int, uint*, void>)LoadRequired("glGenBuffers");
        GenQueries = (delegate* unmanaged<int, uint*, void>)LoadOptional("glGenQueries");
        DeleteQueries = (delegate* unmanaged<int, uint*, void>)LoadOptional("glDeleteQueries");
        QueryCounter = (delegate* unmanaged<uint, uint, void>)LoadOptional("glQueryCounter");
        GetQueryObjectui64v = (delegate* unmanaged<uint, uint, ulong*, void>)LoadOptional("glGetQueryObjectui64v");
        DeleteBuffers = (delegate* unmanaged<int, uint*, void>)LoadRequired("glDeleteBuffers");
        BindBuffer = (delegate* unmanaged<uint, uint, void>)LoadRequired("glBindBuffer");
        BufferData = (delegate* unmanaged<uint, nint, void*, uint, void>)LoadRequired("glBufferData");
        BufferSubData = (delegate* unmanaged<uint, nint, nint, void*, void>)LoadRequired("glBufferSubData");
        GetBufferSubData = (delegate* unmanaged<uint, nint, nint, void*, void>)LoadRequired("glGetBufferSubData");
        BindBufferBase = (delegate* unmanaged<uint, uint, uint, void>)LoadRequired("glBindBufferBase");
        BindBufferRange = (delegate* unmanaged<uint, uint, uint, nint, nint, void>)LoadRequired("glBindBufferRange");
        CopyBufferSubData = (delegate* unmanaged<uint, uint, nint, nint, nint, void>)LoadRequired("glCopyBufferSubData");
        MapBufferRange = (delegate* unmanaged<uint, nint, nint, uint, void*>)LoadRequired("glMapBufferRange");
        UnmapBuffer = (delegate* unmanaged<uint, byte>)LoadRequired("glUnmapBuffer");

        GenVertexArrays = (delegate* unmanaged<int, uint*, void>)LoadRequired("glGenVertexArrays");
        DeleteVertexArrays = (delegate* unmanaged<int, uint*, void>)LoadRequired("glDeleteVertexArrays");
        BindVertexArray = (delegate* unmanaged<uint, void>)LoadRequired("glBindVertexArray");
        EnableVertexAttribArray = (delegate* unmanaged<uint, void>)LoadRequired("glEnableVertexAttribArray");
        DisableVertexAttribArray = (delegate* unmanaged<uint, void>)LoadRequired("glDisableVertexAttribArray");
        VertexAttribPointer = (delegate* unmanaged<uint, int, uint, byte, int, void*, void>)LoadRequired("glVertexAttribPointer");
        VertexAttribIPointer = (delegate* unmanaged<uint, int, uint, int, void*, void>)LoadRequired("glVertexAttribIPointer");
        VertexAttribDivisor = (delegate* unmanaged<uint, uint, void>)LoadRequired("glVertexAttribDivisor");
        VertexAttrib4fv = (delegate* unmanaged<uint, float*, void>)LoadRequired("glVertexAttrib4fv");
        VertexAttribI4iv = (delegate* unmanaged<uint, int*, void>)LoadRequired("glVertexAttribI4iv");
        VertexAttribI4uiv = (delegate* unmanaged<uint, uint*, void>)LoadRequired("glVertexAttribI4uiv");

        GenTextures = (delegate* unmanaged<int, uint*, void>)LoadRequired("glGenTextures");
        DeleteTextures = (delegate* unmanaged<int, uint*, void>)LoadRequired("glDeleteTextures");
        ActiveTexture = (delegate* unmanaged<uint, void>)LoadRequired("glActiveTexture");
        BindTexture = (delegate* unmanaged<uint, uint, void>)LoadRequired("glBindTexture");
        TexParameteri = (delegate* unmanaged<uint, uint, int, void>)LoadRequired("glTexParameteri");
        TexParameteriv = (delegate* unmanaged<uint, uint, int*, void>)LoadRequired("glTexParameteriv");
        TexParameterf = (delegate* unmanaged<uint, uint, float, void>)LoadRequired("glTexParameterf");
        TexImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)LoadRequired("glTexImage2D");
        TexSubImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)LoadRequired("glTexSubImage2D");
        CompressedTexImage2D = (delegate* unmanaged<uint, int, uint, int, int, int, int, void*, void>)LoadRequired("glCompressedTexImage2D");
        CompressedTexSubImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, int, void*, void>)LoadRequired("glCompressedTexSubImage2D");
        TexImage3D = (delegate* unmanaged<uint, int, int, int, int, int, int, uint, uint, void*, void>)LoadRequired("glTexImage3D");
        TexSubImage3D = (delegate* unmanaged<uint, int, int, int, int, int, int, int, uint, uint, void*, void>)LoadRequired("glTexSubImage3D");
        CompressedTexImage3D = (delegate* unmanaged<uint, int, uint, int, int, int, int, int, void*, void>)LoadRequired("glCompressedTexImage3D");
        CompressedTexSubImage3D = (delegate* unmanaged<uint, int, int, int, int, int, int, int, uint, int, void*, void>)LoadRequired("glCompressedTexSubImage3D");
        TexImage2DMultisample = (delegate* unmanaged<uint, int, uint, int, int, byte, void>)LoadRequired("glTexImage2DMultisample");
        TexBuffer = (delegate* unmanaged<uint, uint, uint, void>)LoadRequired("glTexBuffer");
        TextureView = (delegate* unmanaged<uint, uint, uint, uint, uint, uint, uint, uint, void>)LoadOptional("glTextureView");
        GenerateMipmap = (delegate* unmanaged<uint, void>)LoadRequired("glGenerateMipmap");
        GetTexImage = (delegate* unmanaged<uint, int, uint, uint, void*, void>)LoadRequired("glGetTexImage");
        CopyImageSubData = (delegate* unmanaged<uint, uint, int, int, int, int, uint, uint, int, int, int, int, int, int, int, void>)LoadOptional("glCopyImageSubData");

        GenSamplers = (delegate* unmanaged<int, uint*, void>)LoadRequired("glGenSamplers");
        DeleteSamplers = (delegate* unmanaged<int, uint*, void>)LoadRequired("glDeleteSamplers");
        BindSampler = (delegate* unmanaged<uint, uint, void>)LoadRequired("glBindSampler");
        SamplerParameteri = (delegate* unmanaged<uint, uint, int, void>)LoadRequired("glSamplerParameteri");
        SamplerParameterf = (delegate* unmanaged<uint, uint, float, void>)LoadRequired("glSamplerParameterf");
        SamplerParameterfv = (delegate* unmanaged<uint, uint, float*, void>)LoadRequired("glSamplerParameterfv");

        GenFramebuffers = (delegate* unmanaged<int, uint*, void>)LoadRequired("glGenFramebuffers");
        DeleteFramebuffers = (delegate* unmanaged<int, uint*, void>)LoadRequired("glDeleteFramebuffers");
        BindFramebuffer = (delegate* unmanaged<uint, uint, void>)LoadRequired("glBindFramebuffer");
        FramebufferTexture = (delegate* unmanaged<uint, uint, uint, int, void>)LoadRequired("glFramebufferTexture");
        FramebufferTexture2D = (delegate* unmanaged<uint, uint, uint, uint, int, void>)LoadRequired("glFramebufferTexture2D");
        FramebufferTextureLayer = (delegate* unmanaged<uint, uint, uint, int, int, void>)LoadRequired("glFramebufferTextureLayer");
        CheckFramebufferStatus = (delegate* unmanaged<uint, uint>)LoadRequired("glCheckFramebufferStatus");
        DrawBuffers = (delegate* unmanaged<int, uint*, void>)LoadRequired("glDrawBuffers");
        DrawBuffer = (delegate* unmanaged<uint, void>)LoadRequired("glDrawBuffer");
        ReadBuffer = (delegate* unmanaged<uint, void>)LoadRequired("glReadBuffer");
        BlitFramebuffer = (delegate* unmanaged<int, int, int, int, int, int, int, int, uint, uint, void>)LoadRequired("glBlitFramebuffer");
        ReadPixels = (delegate* unmanaged<int, int, int, int, uint, uint, void*, void>)LoadRequired("glReadPixels");

        CreateShader = (delegate* unmanaged<uint, uint>)LoadRequired("glCreateShader");
        DeleteShader = (delegate* unmanaged<uint, void>)LoadRequired("glDeleteShader");
        ShaderSource = (delegate* unmanaged<uint, int, byte**, int*, void>)LoadRequired("glShaderSource");
        CompileShader = (delegate* unmanaged<uint, void>)LoadRequired("glCompileShader");
        GetShaderiv = (delegate* unmanaged<uint, uint, int*, void>)LoadRequired("glGetShaderiv");
        GetShaderInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)LoadRequired("glGetShaderInfoLog");
        CreateProgram = (delegate* unmanaged<uint>)LoadRequired("glCreateProgram");
        DeleteProgram = (delegate* unmanaged<uint, void>)LoadRequired("glDeleteProgram");
        AttachShader = (delegate* unmanaged<uint, uint, void>)LoadRequired("glAttachShader");
        DetachShader = (delegate* unmanaged<uint, uint, void>)LoadRequired("glDetachShader");
        LinkProgram = (delegate* unmanaged<uint, void>)LoadRequired("glLinkProgram");
        GetProgramiv = (delegate* unmanaged<uint, uint, int*, void>)LoadRequired("glGetProgramiv");
        GetProgramInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)LoadRequired("glGetProgramInfoLog");
        UseProgram = (delegate* unmanaged<uint, void>)LoadRequired("glUseProgram");
        GetUniformLocation = (delegate* unmanaged<uint, byte*, int>)LoadRequired("glGetUniformLocation");
        Uniform1i = (delegate* unmanaged<int, int, void>)LoadRequired("glUniform1i");
        GetTextureHandleARB = (delegate* unmanaged<uint, ulong>)LoadOptional("glGetTextureHandleARB");
        GetTextureSamplerHandleARB = (delegate* unmanaged<uint, uint, ulong>)LoadOptional("glGetTextureSamplerHandleARB");
        MakeTextureHandleResidentARB = (delegate* unmanaged<ulong, void>)LoadOptional("glMakeTextureHandleResidentARB");
        MakeTextureHandleNonResidentARB = (delegate* unmanaged<ulong, void>)LoadOptional("glMakeTextureHandleNonResidentARB");
        UniformHandleui64ARB = (delegate* unmanaged<int, ulong, void>)LoadOptional("glUniformHandleui64ARB");
        GetUniformBlockIndex = (delegate* unmanaged<uint, byte*, uint>)LoadRequired("glGetUniformBlockIndex");
        UniformBlockBinding = (delegate* unmanaged<uint, uint, uint, void>)LoadRequired("glUniformBlockBinding");
        _getProgramResourceIndex = (delegate* unmanaged<uint, uint, byte*, uint>)LoadOptional("glGetProgramResourceIndex");
        _shaderStorageBlockBinding = (delegate* unmanaged<uint, uint, uint, void>)LoadOptional("glShaderStorageBlockBinding");
        GetProgramBinary = (delegate* unmanaged<uint, int, int*, uint*, void*, void>)LoadOptional("glGetProgramBinary");
        ProgramBinary = (delegate* unmanaged<uint, uint, void*, int, void>)LoadOptional("glProgramBinary");
        ProgramParameteri = (delegate* unmanaged<uint, uint, int, void>)LoadOptional("glProgramParameteri");

        uint[] supportedBinaryFormats = Array.Empty<uint>();
        if (GetProgramBinary != null && ProgramBinary != null && ProgramParameteri != null)
        {
            DrainErrors();
            int numFormats = GetInteger(GL_NUM_PROGRAM_BINARY_FORMATS);
            if (GetError() == GL_NO_ERROR && numFormats > 0)
            {
                supportedBinaryFormats = new uint[numFormats];
                fixed (uint* ptr = supportedBinaryFormats)
                {
                    GetIntegerv(GL_PROGRAM_BINARY_FORMATS, (int*)ptr);
                }
                if (GetError() != GL_NO_ERROR)
                {
                    DrainErrors();
                    supportedBinaryFormats = Array.Empty<uint>();
                }
            }
            else
            {
                DrainErrors();
            }
        }
        SupportedProgramBinaryFormats = supportedBinaryFormats;
        SupportsProgramBinary = supportedBinaryFormats.Length > 0;

        DrawArrays = (delegate* unmanaged<uint, int, int, void>)LoadRequired("glDrawArrays");
        DrawElements = (delegate* unmanaged<uint, int, uint, void*, void>)LoadRequired("glDrawElements");
        DrawElementsBaseVertex = (delegate* unmanaged<uint, int, uint, void*, int, void>)LoadRequired("glDrawElementsBaseVertex");
        DrawElementsInstanced = (delegate* unmanaged<uint, int, uint, void*, int, void>)LoadRequired("glDrawElementsInstanced");
        DrawElementsInstancedBaseVertex = (delegate* unmanaged<uint, int, uint, void*, int, int, void>)LoadRequired("glDrawElementsInstancedBaseVertex");
        DrawElementsInstancedBaseVertexBaseInstance = (delegate* unmanaged<uint, int, uint, void*, int, int, uint, void>)LoadOptional("glDrawElementsInstancedBaseVertexBaseInstance");
        PatchParameteri = (delegate* unmanaged<uint, int, void>)LoadOptional("glPatchParameteri");
        DispatchCompute = (delegate* unmanaged<uint, uint, uint, void>)LoadOptional("glDispatchCompute");
        BindImageTexture = (delegate* unmanaged<uint, uint, int, byte, int, uint, uint, void>)LoadOptional("glBindImageTexture");
        MemoryBarrier = (delegate* unmanaged<uint, void>)LoadOptional("glMemoryBarrier");
    }

    internal string GetAnsiString(uint name)
    {
        byte* ptr = GetString(name);
        return ptr == null ? string.Empty : Marshal.PtrToStringUTF8((nint)ptr) ?? string.Empty;
    }

    internal string GetExtensionString(uint index)
    {
        byte* ptr = GetStringi(GL_EXTENSIONS, index);
        return ptr == null ? string.Empty : Marshal.PtrToStringUTF8((nint)ptr) ?? string.Empty;
    }

    internal int GetIndexedInteger(uint name, uint index)
    {
        if (_getIntegeri == null) throw new NotSupportedException("glGetIntegeri_v is unavailable.");
        int value = 0;
        _getIntegeri(name, index, &value);
        return value;
    }

    internal int GetInteger(uint pname)
    {
        int value = 0;
        GetIntegerv(pname, &value);
        return value;
    }

    internal uint GenBuffer()
    {
        uint id = 0;
        GenBuffers(1, &id);
        return id;
    }

    internal void DeleteBuffer(uint id)
    {
        if (id != 0)
        {
            DeleteBuffers(1, &id);
        }
    }

    internal uint GenVertexArray()
    {
        uint id = 0;
        GenVertexArrays(1, &id);
        return id;
    }

    internal void DeleteVertexArray(uint id)
    {
        if (id != 0)
        {
            DeleteVertexArrays(1, &id);
        }
    }

    internal uint GenTexture()
    {
        uint id = 0;
        GenTextures(1, &id);
        return id;
    }

    internal void DeleteTexture(uint id)
    {
        if (id != 0)
        {
            DeleteTextures(1, &id);
        }
    }

    internal uint GenSampler()
    {
        uint id = 0;
        GenSamplers(1, &id);
        return id;
    }

    internal void DeleteSampler(uint id)
    {
        if (id != 0)
        {
            DeleteSamplers(1, &id);
        }
    }

    internal uint GenFramebuffer()
    {
        uint id = 0;
        GenFramebuffers(1, &id);
        return id;
    }

    internal void DeleteFramebuffer(uint id)
    {
        if (id != 0)
        {
            DeleteFramebuffers(1, &id);
        }
    }

    internal int GetUniformLocationUtf8(uint program, string name)
    {
        Span<byte> stack = stackalloc byte[128];
        int maxBytes = Encoding.UTF8.GetMaxByteCount(name.Length) + 1;
        byte[]? rented = maxBytes > stack.Length ? new byte[maxBytes] : null;
        Span<byte> buffer = rented ?? stack;
        int written = Encoding.UTF8.GetBytes(name, buffer);
        buffer[written] = 0;
        fixed (byte* ptr = buffer)
        {
            return GetUniformLocation(program, ptr);
        }
    }

    internal uint GetUniformBlockIndexUtf8(uint program, string name)
    {
        Span<byte> stack = stackalloc byte[128];
        int maxBytes = Encoding.UTF8.GetMaxByteCount(name.Length) + 1;
        byte[]? rented = maxBytes > stack.Length ? new byte[maxBytes] : null;
        Span<byte> buffer = rented ?? stack;
        int written = Encoding.UTF8.GetBytes(name, buffer);
        buffer[written] = 0;
        fixed (byte* ptr = buffer)
        {
            return GetUniformBlockIndex(program, ptr);
        }
    }

    internal void MapStorageBlock(uint program, string name, int binding)
    {
        const uint shaderStorageBlock = 0x92E6;
        if (_getProgramResourceIndex == null || _shaderStorageBlockBinding == null)
            throw new NotSupportedException("OpenGL storage block reflection is unavailable.");
        var bytes = Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* ptr = bytes)
        {
            uint index = _getProgramResourceIndex(program, shaderStorageBlock, ptr);
            if (index == GL_INVALID_INDEX)
                throw new InvalidOperationException($"Storage block {name} is not active in the linked program.");
            _shaderStorageBlockBinding(program, index, checked((uint)binding));
        }
    }

    internal uint CompileShaderStage(uint shaderType, string source)
    {
        uint shader = CreateShader(shaderType);
        if (shader == 0)
        {
            throw new InvalidOperationException($"OpenGL failed to allocate shader object of type 0x{shaderType:X}.");
        }

        try
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(source);
            int length = utf8.Length;
            fixed (byte* srcPtr = utf8)
            {
                byte* p = srcPtr;
                ShaderSource(shader, 1, &p, &length);
            }
            CompileShader(shader);

            int status = 0;
            GetShaderiv(shader, GL_COMPILE_STATUS, &status);
            if (status == 0)
            {
                string log = ReadShaderInfoLog(shader);
                throw new InvalidOperationException($"OpenGL shader compilation failed (0x{shaderType:X}): {log}");
            }
            return shader;
        }
        catch
        {
            DeleteShader(shader);
            throw;
        }
    }

    internal uint LinkProgramStages(ReadOnlySpan<uint> shaders, bool retrievableBinary = false)
    {
        uint program = CreateProgram();
        if (program == 0)
        {
            throw new InvalidOperationException("OpenGL failed to allocate program object.");
        }

        try
        {
            for (int i = 0; i < shaders.Length; i++)
            {
                AttachShader(program, shaders[i]);
            }
            if (retrievableBinary && SupportsProgramBinary)
            {
                ProgramParameteri(program, GL_PROGRAM_BINARY_RETRIEVABLE_HINT, 1);
            }
            LinkProgram(program);

            int status = 0;
            GetProgramiv(program, GL_LINK_STATUS, &status);
            if (status == 0)
            {
                string log = ReadProgramInfoLog(program);
                throw new InvalidOperationException($"OpenGL program link failed: {log}");
            }

            for (int i = 0; i < shaders.Length; i++)
            {
                DetachShader(program, shaders[i]);
            }
            return program;
        }
        catch
        {
            DeleteProgram(program);
            throw;
        }
    }

    internal bool IsProgramBinaryFormatSupported(uint binaryFormat)
    {
        if (!SupportsProgramBinary)
        {
            return false;
        }
        var formats = SupportedProgramBinaryFormats;
        for (int i = 0; i < formats.Length; i++)
        {
            if (formats[i] == binaryFormat)
            {
                return true;
            }
        }
        return false;
    }

    internal uint TryLoadProgramBinary(ReadOnlySpan<byte> payload)
    {
        if (!SupportsProgramBinary || payload.Length <= sizeof(uint))
        {
            return 0;
        }
        uint binaryFormat = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, sizeof(uint)));
        if (!IsProgramBinaryFormatSupported(binaryFormat))
        {
            return 0;
        }

        DrainErrors();
        uint program = CreateProgram();
        if (program == 0)
        {
            DrainErrors();
            return 0;
        }

        try
        {
            var binarySpan = payload.Slice(sizeof(uint));
            fixed (byte* ptr = binarySpan)
            {
                ProgramBinary(program, binaryFormat, ptr, binarySpan.Length);
            }
            if (GetError() != GL_NO_ERROR)
            {
                DrainErrors();
                DeleteProgram(program);
                return 0;
            }

            int status = 0;
            GetProgramiv(program, GL_LINK_STATUS, &status);
            if (GetError() != GL_NO_ERROR || status == 0)
            {
                DrainErrors();
                DeleteProgram(program);
                return 0;
            }
            return program;
        }
        catch
        {
            DrainErrors();
            DeleteProgram(program);
            return 0;
        }
    }

    internal byte[]? TryExtractProgramBinary(uint program)
    {
        if (!SupportsProgramBinary || program == 0)
        {
            return null;
        }

        DrainErrors();
        int binaryLength = 0;
        GetProgramiv(program, GL_PROGRAM_BINARY_LENGTH, &binaryLength);
        if (GetError() != GL_NO_ERROR || binaryLength <= 0)
        {
            DrainErrors();
            return null;
        }

        byte[] payload = new byte[sizeof(uint) + binaryLength];
        int written = 0;
        uint binaryFormat = 0;
        fixed (byte* ptr = payload)
        {
            GetProgramBinary(program, binaryLength, &written, &binaryFormat, ptr + sizeof(uint));
        }
        if (GetError() != GL_NO_ERROR || written <= 0 || written > binaryLength || !IsProgramBinaryFormatSupported(binaryFormat))
        {
            DrainErrors();
            return null;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, sizeof(uint)), binaryFormat);
        if (written < binaryLength)
        {
            return payload.AsSpan(0, sizeof(uint) + written).ToArray();
        }
        return payload;
    }

    internal string ReadShaderInfoLog(uint shader)
    {
        int logLength = 0;
        GetShaderiv(shader, GL_INFO_LOG_LENGTH, &logLength);
        if (logLength <= 1)
        {
            return "(no shader info log)";
        }
        var buffer = new byte[logLength];
        int written = 0;
        fixed (byte* ptr = buffer)
        {
            GetShaderInfoLog(shader, logLength, &written, ptr);
        }
        return Encoding.UTF8.GetString(buffer, 0, Math.Clamp(written, 0, logLength)).TrimEnd('\0', '\r', '\n');
    }

    internal string ReadProgramInfoLog(uint program)
    {
        int logLength = 0;
        GetProgramiv(program, GL_INFO_LOG_LENGTH, &logLength);
        if (logLength <= 1)
        {
            return "(no program info log)";
        }
        var buffer = new byte[logLength];
        int written = 0;
        fixed (byte* ptr = buffer)
        {
            GetProgramInfoLog(program, logLength, &written, ptr);
        }
        return Encoding.UTF8.GetString(buffer, 0, Math.Clamp(written, 0, logLength)).TrimEnd('\0', '\r', '\n');
    }

    internal void DrainErrors()
    {
        for (int i = 0; i < 32 && GetError() != GL_NO_ERROR; i++)
        {
        }
    }

    internal void CheckError(string operation, long requestedBytes = 0)
    {
        uint firstError = GL_NO_ERROR;
        bool sawOom = false;
        for (int i = 0; i < 32; i++)
        {
            uint err = GetError();
            if (err == GL_NO_ERROR)
            {
                break;
            }
            if (err == GL_OUT_OF_MEMORY)
            {
                sawOom = true;
            }
            else if (firstError == GL_NO_ERROR)
            {
                firstError = err;
            }
        }

        if (sawOom)
        {
            throw new GpuMemoryAllocationException(
                $"OpenGL out of memory (0x{GL_OUT_OF_MEMORY:X4}) during {operation}.",
                GpuAllocationFailureKind.OutOfDeviceMemory,
                "OpenGL",
                requestedBytes: requestedBytes,
                nativeErrorCode: unchecked((int)GL_OUT_OF_MEMORY));
        }
        if (firstError != GL_NO_ERROR)
        {
            throw new InvalidOperationException($"OpenGL error 0x{firstError:X4} during {operation}.");
        }
    }

    internal long MeasureProgramBytes(uint program, long fallbackSourceBytes)
    {
        if (program == 0)
        {
            return Math.Max(0L, fallbackSourceBytes);
        }
        int binaryLength = 0;
        GetProgramiv(program, GL_PROGRAM_BINARY_LENGTH, &binaryLength);
        uint err = GetError();
        if (err != GL_NO_ERROR)
        {
            DrainErrors();
            return Math.Max(0L, fallbackSourceBytes);
        }
        return binaryLength > 0 ? binaryLength : Math.Max(0L, fallbackSourceBytes);
    }
}
