/* Standalone driver test. The managed test writes the exact sources under test.
 * EGL 1.5 sections 3.4, 3.5, 3.7; GL 4.5 core and ES 3.1 sections 7, 11, 17.
 * Only the API entry points used by this test are resolved, without an SDK. */
#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#ifdef _WIN32
#include <windows.h>
#define symbol(name) ((Proc)GetProcAddress(library, name))
#else
#include <dlfcn.h>
#define symbol(name) dlsym(library, name)
#endif

typedef unsigned U;
typedef void *Handle;
typedef void (*Proc)(void);
#define EGL_API(X) \
    X(Proc, GetProcAddress, const char *) \
    X(U, GetError, void) \
    X(Handle, GetDisplay, Handle) \
    X(U, Initialize, Handle, int *, int *) \
    X(U, BindAPI, U) \
    X(U, ChooseConfig, Handle, const int *, Handle *, int, int *) \
    X(Handle, CreatePbufferSurface, Handle, Handle, const int *) \
    X(Handle, CreateContext, Handle, Handle, Handle, const int *) \
    X(U, MakeCurrent, Handle, Handle, Handle, Handle) \
    X(U, DestroyContext, Handle, Handle) \
    X(U, DestroySurface, Handle, Handle) \
    X(U, Terminate, Handle)
#define GL_API(X) \
    X(U, GetError, void) \
    X(const char *, GetString, U) \
    X(const char *, GetStringi, U, U) \
    X(void, GetIntegerv, U, int *) \
    X(U, CreateShader, U) \
    X(void, ShaderSource, U, int, const char *const *, const int *) \
    X(void, CompileShader, U) \
    X(void, GetShaderiv, U, U, int *) \
    X(void, GetShaderInfoLog, U, int, int *, char *) \
    X(void, DeleteShader, U) \
    X(U, CreateProgram, void) \
    X(void, AttachShader, U, U) \
    X(void, LinkProgram, U) \
    X(void, GetProgramiv, U, U, int *) \
    X(void, GetProgramInfoLog, U, int, int *, char *) \
    X(void, UseProgram, U) \
    X(void, DeleteProgram, U) \
    X(void, GenBuffers, int, U *) \
    X(void, BindBuffer, U, U) \
    X(void, BindBufferBase, U, U, U) \
    X(void, BufferData, U, ptrdiff_t, const void *, U) \
    X(void, DeleteBuffers, int, const U *) \
    X(void, GenVertexArrays, int, U *) \
    X(void, BindVertexArray, U) \
    X(void, DeleteVertexArrays, int, const U *) \
    X(void, VertexAttribPointer, U, int, U, unsigned char, int, const void *) \
    X(void, EnableVertexAttribArray, U) \
    X(void, GenFramebuffers, int, U *) \
    X(void, BindFramebuffer, U, U) \
    X(U, CheckFramebufferStatus, U) \
    X(void, FramebufferTexture2D, U, U, U, U, int) \
    X(void, DeleteFramebuffers, int, const U *) \
    X(void, GenTextures, int, U *) \
    X(void, ActiveTexture, U) \
    X(void, BindTexture, U, U) \
    X(void, TexStorage2D, U, int, U, int, int) \
    X(void, TexSubImage2D, U, int, int, int, int, int, U, U, const void *) \
    X(void, DeleteTextures, int, const U *) \
    X(void, GenSamplers, int, U *) \
    X(void, BindSampler, U, U) \
    X(void, SamplerParameteri, U, U, int) \
    X(void, DeleteSamplers, int, const U *) \
    X(int, GetUniformLocation, U, const char *) \
    X(void, Uniform1i, int, int) \
    X(void, GetUniformiv, U, int, int *) \
    X(U, GetUniformBlockIndex, U, const char *) \
    X(void, UniformBlockBinding, U, U, U) \
    X(void, GetActiveUniformBlockiv, U, U, U, int *) \
    X(void, DrawBuffers, int, const U *) \
    X(void, ClearBufferfv, U, int, const float *) \
    X(void, Viewport, int, int, int, int) \
    X(void, DrawArrays, U, int, int) \
    X(void, ReadBuffer, U) \
    X(void, ReadPixels, int, int, int, int, U, U, void *)
#define COMPUTE_API(X) \
    X(void, DispatchCompute, U, U, U) \
    X(void, MemoryBarrier, U) \
    X(void *, MapBufferRange, U, ptrdiff_t, ptrdiff_t, U) \
    X(unsigned char, UnmapBuffer, U) \
    X(void, GetProgramInterfaceiv, U, U, U, int *) \
    X(void, GetProgramResourceiv, U, U, U, int, const U *, int, int *, int *)
#define EGL_DECL(t, n, ...) static t (*egl##n)(__VA_ARGS__);
#define GL_DECL(t, n, ...) static t (*gl##n)(__VA_ARGS__);
EGL_API(EGL_DECL)
GL_API(GL_DECL)
COMPUTE_API(GL_DECL)

static void require(int ok, const char *message)
{
    if (!ok) {
        fprintf(stderr, "%s\n", message);
        exit(EXIT_FAILURE);
    }
}

#define CHECK_EGL(expr) do { if (!(expr)) { \
    fprintf(stderr, #expr " EGL error 0x%x\n", eglGetError()); exit(EXIT_FAILURE); } } while (0)
#define LOAD_EGL(t, n, ...) egl##n = (t (*)(__VA_ARGS__))symbol("egl" #n); require(egl##n != NULL, "Missing egl" #n);
#define LOAD_GL(t, n, ...) gl##n = (t (*)(__VA_ARGS__))eglGetProcAddress("gl" #n); require(gl##n != NULL, "Missing gl" #n);
static Handle display, surface, context;
static int desktop, es30;

static void open_context(const char *route)
{
#ifdef _WIN32
    HMODULE library = LoadLibraryA("libEGL.dll");
#elif defined(__ANDROID__)
    void *library = dlopen("libEGL.so", RTLD_NOW);
#else
    void *library = dlopen("libEGL.so.1", RTLD_NOW);
#endif
    require(library != NULL, "EGL unavailable");
    EGL_API(LOAD_EGL)
    if (!strcmp(route, "angle-vulkan") || !strcmp(route, "angle-d3d11")) {
        typedef Handle (*Platform)(U, Handle, const int *);
        Platform get = (Platform)eglGetProcAddress("eglGetPlatformDisplayEXT");
        require(get != NULL, "EGL_EXT_platform_base unavailable");
        int attributes[] = {0x3203, !strcmp(route, "angle-vulkan") ? 0x3450 : 0x3208, 0x3038};
        display = get(0x3202, NULL, attributes);
    } else {
        require(!strcmp(route, "mesa") || !strcmp(route, "android"), "Unknown route");
        display = eglGetDisplay(NULL);
    }
    CHECK_EGL(display);
    int major, minor, count;
    CHECK_EGL(eglInitialize(display, &major, &minor));
    printf("EGL %d.%d\n", major, minor);
    CHECK_EGL(eglBindAPI(desktop ? 0x30a2 : 0x30a0));
    int config_attrs[] = {0x3033, 1, 0x3040, desktop ? 8 : 64, 0x3024, 8, 0x3023, 8, 0x3022, 8, 0x3038};
    Handle config;
    CHECK_EGL(eglChooseConfig(display, config_attrs, &config, 1, &count));
    require(count == 1, "No pbuffer configuration for this API");
    const int size[] = {0x3057, 8, 0x3056, 8, 0x3038};
    CHECK_EGL((surface = eglCreatePbufferSurface(display, config, size)));
    int attrs[] = {0x3098, desktop ? 4 : 3, 0x30fb, desktop ? 5 : es30 ? 0 : 1, desktop ? 0x30fd : 0x3038, 1, 0x3038};
    CHECK_EGL((context = eglCreateContext(display, config, NULL, attrs)));
    CHECK_EGL(eglMakeCurrent(display, surface, surface, context));
    GL_API(LOAD_GL)
    if (!es30) { COMPUTE_API(LOAD_GL) }
    const char *renderer = glGetString(0x1f01), *version = glGetString(0x1f02);
    printf("Vendor %s\nRenderer %s\nVersion %s\nShading %s\n",
        glGetString(0x1f00), renderer, version, glGetString(0x8b8c));
    glGetIntegerv(0x821b, &major);
    glGetIntegerv(0x821c, &minor);
    require((strstr(version, "OpenGL ES") == NULL) == desktop, "Unexpected API");
    require(major * 10 + minor >= (desktop ? 45 : es30 ? 30 : 31), "Insufficient context version");
    if (desktop) {
        int mask;
        glGetIntegerv(0x9126, &mask);
        require(mask & 1, "Expected a core profile");
    }
    if (!strcmp(route, "mesa"))
        require(strstr(version, "Mesa") && strstr(renderer, "llvmpipe"), "Expected Mesa llvmpipe");
    if (!strncmp(route, "angle-", 6))
        require(strstr(renderer, "ANGLE") && strstr(renderer, !strcmp(route, "angle-vulkan") ? "Vulkan" : "Direct3D11"),
            "Unexpected ANGLE backend");
    glGetIntegerv(0x821d, &count);
    printf("Extensions");
    for (int i = 0; i < count; i++) printf(" %s", glGetStringi(0x1f03, i));
    puts("");
    U limits[] = {0x8824, 0x8cdf, 0x8869, 0x8b4d, 0x8a2f, 0x90dd, 0x90eb, 0x8262};
    for (size_t i = 0; i < (es30 ? 5 : sizeof(limits)/sizeof(*limits)); i++) {
        int value;
        glGetIntegerv(limits[i], &value);
        printf("Limit 0x%x %d\n", limits[i], value);
    }
    require(!glGetError(), "GL capability query failed");
}

static int offset_rejected;
static int status(U object, int program, const char *name)
{
    int ok = 0, length = 0;
    offset_rejected = 0;
    void (*query)(U, U, int *) = program ? glGetProgramiv : glGetShaderiv;
    query(object, program ? 0x8b82 : 0x8b81, &ok);
    query(object, 0x8b84, &length);
    printf("%s %s %s\n", program ? "Link" : "Compile", name, ok ? "pass" : "fail");
    if (length > 1) {
        char *log = malloc((size_t)length);
        require(log != NULL, "Log allocation failed");
        (program ? glGetProgramInfoLog : glGetShaderInfoLog)(object, length, NULL, log);
        offset_rejected = !ok && strstr(log, "offset can only be used with std430 and std140 layouts");
        puts(log);
        free(log);
    }
    return ok;
}

static U compile(U stage, const char *name, const char *source)
{
    U shader = glCreateShader(stage);
    glShaderSource(shader, 1, &source, NULL);
    glCompileShader(shader);
    if (status(shader, 0, name)) return shader;
    glDeleteShader(shader);
    return 0;
}

static U read_shader(U stage, const char *name)
{
    FILE *file = fopen(name, "rb");
    if (!file) { perror(name); exit(EXIT_FAILURE); }
    require(!fseek(file, 0, SEEK_END), "Seek failed");
    long size = ftell(file);
    require(size > 0, "Invalid shader length");
    rewind(file);
    char *text = malloc((size_t)size + 1);
    require(text && fread(text, 1, (size_t)size, file) == (size_t)size, "Read failed");
    fclose(file);
    text[size] = 0;
    U shader = compile(stage, name, text);
    free(text);
    return shader;
}

static U link_program(const char *name, U shader, U vertex)
{
    U program = glCreateProgram();
    glAttachShader(program, shader);
    if (vertex) glAttachShader(program, vertex);
    glLinkProgram(program);
    if (status(program, 1, name)) return program;
    glDeleteProgram(program);
    return 0;
}

static int check_gl(const char *label)
{
    U error = glGetError();
    if (error) fprintf(stderr, "%s GL error 0x%x\n", label, error);
    return !error;
}

static int check_layout(U program, int offset, int stride)
{
    int count;
    glGetProgramInterfaceiv(program, 0x92e5, 0x92f5, &count); /* GL_BUFFER_VARIABLE */
    const U properties[] = {0x92fc, 0x92fe}; /* GL_OFFSET, GL_ARRAY_STRIDE */
    int found = 0;
    for (int i = 0; i < count; i++) {
        int values[2];
        glGetProgramResourceiv(program, 0x92e5, (U)i, 2, properties, 2, NULL, values);
        printf("Layout member=%d offset=%d stride=%d\n", i, values[0], values[1]);
        if (values[0] == offset && values[1] == stride) found++;
    }
    return found == 1 && check_gl("SSBO reflection");
}

static int dispatch(U program, int offset, int wrong_entry)
{
    const uint32_t input[] = {0, 1, 7, 15, 0x12345678, 0xaabbccdd};
    const uint32_t kernel[] = {1, 4, 22, 46, 0x12345678, 0xaabbccdd};
    uint32_t expected[6], result[6];
    memcpy(expected, offset ? input : kernel, sizeof(expected));
    if (offset) expected[offset / 4] = 1;
    if (!wrong_entry && !check_layout(program, offset, offset ? 8 : 4)) return 0;
    U buffer;
    glGenBuffers(1, &buffer);
    glBindBuffer(0x90d2, buffer);
    glBufferData(0x90d2, sizeof(input), input, 0x88e8);
    glBindBufferBase(0x90d2, 0, buffer);
    glDispatchCompute(offset ? 1 : 4, 1, 1);
    glMemoryBarrier(0x200); /* GL_BUFFER_UPDATE_BARRIER_BIT before a synchronous map */
    const void *mapped = glMapBufferRange(0x90d2, 0, sizeof(result), 1);
    int ok = 0;
    if (mapped) {
        memcpy(result, mapped, sizeof(result));
        require(glUnmapBuffer(0x90d2), "Mapped buffer became invalid");
        ok = !memcmp(result, expected, sizeof(result));
        printf("Buffer [%u,%u,%u,%u,0x%08x,0x%08x]\n",
            result[0], result[1], result[2], result[3], result[4], result[5]);
    }
    glDeleteBuffers(1, &buffer);
    return check_gl("Dispatch") && (wrong_entry ? mapped && !ok && !memcmp(result, input, sizeof(input)) : ok);
}

enum fault { CLEAN, LOST_TARGET, WRONG_BINDING, DOUBLE_SRGB, STALE_PROGRAM, TRANSPOSED, INVERTED_V };

static int pixels(int index, const unsigned char expected[4], int tolerance, enum fault fault, int components)
{
    unsigned char rgba[8 * 8 * 4];
    glReadBuffer(0x8ce0 + index);
    glReadPixels(0, 0, 8, 8, 0x1908, 0x1401, rgba);
    if (!check_gl("ReadPixels")) return 0;
    int delta = 0;
    for (size_t i = 0; i < sizeof(rgba); i++) {
        if ((int)(i % 4) >= components) continue;
        int channel = rgba[i];
        if (fault == DOUBLE_SRGB && i % 4 != 3) {
            double value = channel / 255.0;
            channel = (int)round(255.0 * (value <= 0.0031308 ? 12.92 * value : 1.055 * pow(value, 1.0 / 2.4) - 0.055));
        }
        int diff = abs(channel - expected[i % 4]);
        if (diff > delta) delta = diff;
    }
    printf("Pixels attachment=%d count=64 rgba=[%u,%u,%u,%u] maxDelta=%d tolerance=%d components=%d\n",
        index, rgba[0], rgba[1], rgba[2], rgba[3], delta, tolerance, components);
    int must_differ = fault == DOUBLE_SRGB || fault == WRONG_BINDING || fault == STALE_PROGRAM ||
        (fault == LOST_TARGET && index == 2);
    return must_differ ? delta > tolerance : delta <= tolerance;
}

static void sample_texture(U program, const char *name, int unit, U texture, U sampler, int filter)
{
    int location = glGetUniformLocation(program, name), active;
    require(location >= 0, "Sampler missing from linked program");
    if (es30) glUniform1i(location, unit);
    glGetUniformiv(program, location, &active);
    require(active == unit, "Texture unit differs from emission plan");
    glActiveTexture(0x84c0 + unit);
    glBindTexture(0x0de1, texture);
    glSamplerParameteri(sampler, 0x2800, filter);
    glSamplerParameteri(sampler, 0x2801, filter);
    glBindSampler(unit, sampler);
}

static void image(U texture, const unsigned char *rgba)
{
    glBindTexture(0x0de1, texture);
    glTexStorage2D(0x0de1, 1, 0x8058, 2, 2);
    glTexSubImage2D(0x0de1, 0, 0, 0, 2, 2, 0x1908, 0x1401, rgba);
}

enum scenario { POSITION, COLORS, KERNEL, COMPILE_LINK, EARLY, SWAP, FILTERS, SHARED, UNIFORM, NATURAL, GAP };
static int draw(U program, enum scenario test, enum fault fault)
{
    const unsigned char red[] = {255,0,0,255}, green[] = {0,255,0,255}, blue[] = {0,0,255,255};
    const unsigned char filtered[] = {207,32,32,255}, shared[] = {128,128,0,255};
    const unsigned char grid[] = {255,0,0,255, 0,255,0,255, 0,0,255,255, 255,255,255,255};
    const unsigned char leaf[] = {0,255,0,255, 0,255,0,255, 0,255,0,255, 0,255,0,255};
    const U attachments[] = {0x8ce0,0,0x8ce2};
    const float triangle[] = {-1,-1,0,1, 3,-1,0,1, -1,3,0,1};
    U framebuffer, vao, buffers[2], textures[4], samplers[2];
    glGenFramebuffers(1, &framebuffer);
    glBindFramebuffer(0x8d40, framebuffer);
    glGenTextures(4, textures);
    glGenSamplers(2, samplers);
    glActiveTexture(0x84c0);
    for (int n = 0; n < (test == COLORS ? 2 : 1); n++) {
        glBindTexture(0x0de1, textures[n]);
        glTexStorage2D(0x0de1, 1, 0x8058, 8, 8);
        glFramebufferTexture2D(0x8d40, attachments[n * 2], 0x0de1, textures[n], 0);
    }
    glDrawBuffers(test == COLORS ? 3 : 1, attachments);
    require(glCheckFramebufferStatus(0x8d40) == 0x8cd5, "Incomplete RGBA8 framebuffer");
    if (fault == LOST_TARGET) {
        const float sentinel[] = {0,0,1,1};
        glClearBufferfv(0x1800, 2, sentinel);
        glDrawBuffers(1, attachments);
    }
    glGenVertexArrays(1, &vao);
    glBindVertexArray(vao);
    glGenBuffers(2, buffers);
    glBindBuffer(0x8892, buffers[0]);
    glBufferData(0x8892, sizeof(triangle), triangle, 0x88e4);
    glVertexAttribPointer(0, 4, 0x1406, 0, 4 * sizeof(float), NULL);
    glEnableVertexAttribArray(0);
    if (test == FILTERS || test == SHARED) {
        image(textures[2], grid);
        if (test == SHARED || fault == WRONG_BINDING) image(textures[3], leaf);
        sample_texture(program, "Fragment_pair13_14", 1, textures[2], samplers[0], 0x2600);
        if (test == SHARED)
            sample_texture(program, "Fragment_pair15_14", 2, textures[3], samplers[0], 0x2600);
        else
            sample_texture(program, "Fragment_pair13_15", 2, fault == WRONG_BINDING ? textures[3] : textures[2], samplers[1], 0x2601);
    }
    if (test == UNIFORM) {
        const float value[] = {0,0,1,1};
        U block = glGetUniformBlockIndex(program, "Fragment_Block7");
        require(block != UINT32_MAX, "Uniform block missing from linked program");
        if (es30) glUniformBlockBinding(program, block, 0);
        int binding;
        glGetActiveUniformBlockiv(program, block, 0x8a3f, &binding);
        require(binding == 0, "Incorrect uniform block binding");
        glBindBuffer(0x8a11, buffers[1]);
        glBufferData(0x8a11, sizeof(value), value, 0x88e4);
        glBindBufferBase(0x8a11, 0, buffers[1]);
    }
    glViewport(0, 0, 8, 8);
    glDrawArrays(4, 0, 3);
    int ok = pixels(0, test == COLORS || test == EARLY || fault == STALE_PROGRAM ? red : test == SWAP ? green :
        test == UNIFORM ? blue : test == SHARED ? shared : filtered, test == FILTERS || test == SHARED, fault, test == EARLY ? 1 : 4);
    if (test == COLORS) ok &= pixels(2, green, 0, fault, 4);
    glDeleteSamplers(2, samplers);
    glDeleteTextures(4, textures);
    glDeleteFramebuffers(1, &framebuffer);
    glDeleteVertexArrays(1, &vao);
    glDeleteBuffers(2, buffers);
    return check_gl("Draw") && ok;
}

/* The inverse of M = ((2,1),(-1,3)) maps each requested clip corner
 * to a vertex. Substituting inverse(transpose(M)) simulates a transposed
 * upload without changing a single instruction in the shader under test. */
static int transform(U program, enum fault fault)
{
    const unsigned char grid[] = {255,0,0,255, 0,255,0,255, 0,0,255,255, 255,255,255,255};
    const unsigned char expected[] = {128,0,0,255, 0,64,0,255, 0,0,255,255, 128,64,255,255};
    const float corners[][2] = {{-1,-1}, {1,-1}, {1,1}, {-1,-1}, {1,1}, {-1,1}};
    float vertices[6][4];
    for (int i = 0; i < 6; i++) {
        float x = corners[i][0], y = corners[i][1], sign = fault == TRANSPOSED ? -1 : 1;
        vertices[i][0] = (3 * x - sign * y) / 7;
        vertices[i][1] = (sign * x + 2 * y) / 7;
        vertices[i][2] = (x + 1) / 2;
        vertices[i][3] = ((fault == INVERTED_V ? -y : y) + 1) / 2;
    }
    U framebuffer, vao, vbo, textures[2], sampler;
    glGenFramebuffers(1, &framebuffer);
    glBindFramebuffer(0x8d40, framebuffer);
    glGenTextures(2, textures);
    glActiveTexture(0x84c0);
    glBindTexture(0x0de1, textures[0]);
    glTexStorage2D(0x0de1, 1, 0x8058, 8, 8);
    glFramebufferTexture2D(0x8d40, 0x8ce0, 0x0de1, textures[0], 0);
    require(glCheckFramebufferStatus(0x8d40) == 0x8cd5, "Incomplete transform framebuffer");
    const float clear[] = {0,0,0,0};
    glClearBufferfv(0x1800, 0, clear);
    glGenVertexArrays(1, &vao);
    glBindVertexArray(vao);
    glGenBuffers(1, &vbo);
    glBindBuffer(0x8892, vbo);
    glBufferData(0x8892, sizeof(vertices), vertices, 0x88e4);
    glVertexAttribPointer(0, 2, 0x1406, 0, 4 * sizeof(float), NULL);
    glVertexAttribPointer(4, 2, 0x1406, 0, 4 * sizeof(float), (const void *)(2 * sizeof(float)));
    glEnableVertexAttribArray(0);
    glEnableVertexAttribArray(4);
    glGenSamplers(1, &sampler);
    image(textures[1], grid);
    sample_texture(program, "Fragment_r13", 0, textures[1], sampler, 0x2600);
    glViewport(0, 0, 8, 8);
    glDrawArrays(4, 0, 6);
    unsigned char actual[8 * 8 * 4];
    glReadPixels(0, 0, 8, 8, 0x1908, 0x1401, actual);
    glDeleteSamplers(1, &sampler);
    glDeleteTextures(2, textures);
    glDeleteBuffers(1, &vbo);
    glDeleteVertexArrays(1, &vao);
    glDeleteFramebuffers(1, &framebuffer);
    int incorrect = 0;
    for (int i = 0; i < 64; i++) {
        const int quadrant = (i % 8 >= 4) + 2 * (i >= 32);
        for (int c = 0; c < 4; c++)
            if (abs(actual[i * 4 + c] - expected[quadrant * 4 + c]) > 1) { incorrect++; break; }
    }
    printf("Transform count=64 different=%d\n", incorrect);
    return check_gl("Transform") && (fault == CLEAN ? !incorrect : incorrect > 0);
}

static void close_context(void)
{
    CHECK_EGL(eglMakeCurrent(display, NULL, NULL, NULL));
    CHECK_EGL(eglDestroyContext(display, context));
    CHECK_EGL(eglDestroySurface(display, surface));
    CHECK_EGL(eglTerminate(display));
}

/* Independent compiler controls. Do not rewrite the managed output. No assumption
 * about the error string or failure on other compiler revisions. */
static void compiler_controls(void)
{
    const struct { const char *label, *version, *layout, *fields; } controls[] = {
        {"old-tail", "450", "std430", "layout(offset = 0) uint m0[];"},
        {"natural-tail", "450", "std430", "uint m0[];"},
        {"fixed", "450", "std430", "layout(offset = 0) uint m0[4];"},
        {"header", "450", "std430", "uint h; layout(offset = 4) uint m0[];"},
        {"std140", "450", "std140", "layout(offset = 0) uint m0[];"},
        {"gl440", "440", "std430", "layout(offset = 0) uint m0[];"}
    };
    for (size_t i = 0; i < sizeof(controls)/sizeof(*controls); i++) {
        const char *format = "#version %s core\nlayout(local_size_x = 1) in;\n"
            "layout(%s, binding = 0) buffer Compute_Block10 {\n    %s\n} Compute_r10;\n"
            "void main() { Compute_r10.m0[0] = 1u; }\n";
        int length = snprintf(NULL, 0, format, controls[i].version, controls[i].layout, controls[i].fields);
        require(length > 0, "Compiler control formatting failed");
        char *source = malloc((size_t)length + 1);
        require(source != NULL, "Allocation failed");
        snprintf(source, (size_t)length + 1, format, controls[i].version, controls[i].layout, controls[i].fields);
        U shader = compile(0x91b9, controls[i].label, source);
        if (!strcmp(controls[i].label, "natural-tail") || !strcmp(controls[i].label, "fixed"))
            require(shader != 0, "A required layout control did not compile");
        if (shader) glDeleteShader(shader);
        free(source);
    }
}

static int sensitivity(void)
{
    const struct { const char *label, *file; enum scenario test; enum fault fault; } cases[] = {
        {"anexo", "frag.main.Glsl.frag", COLORS, LOST_TARGET},
        {"binding", "filters.filters.Glsl.frag", FILTERS, WRONG_BINDING},
        {"sRGB", "filters.filters.Glsl.frag", FILTERS, DOUBLE_SRGB},
        {"cache", "phi.swap.Glsl.frag", SWAP, STALE_PROGRAM},
        {"kernel", "workgroup.left.Glsl.comp", KERNEL, CLEAN},
        {"matriz-controle", "tint.tint.Glsl.frag", POSITION, CLEAN},
        {"matriz-transposta", "tint.tint.Glsl.frag", POSITION, TRANSPOSED},
        {"UV", "tint.tint.Glsl.frag", POSITION, INVERTED_V}
    };
    U triangle = read_shader(0x8b31, "vert.main.Glsl.vert");
    U mesh = read_shader(0x8b31, "transform.transform.Glsl.vert");
    require(triangle && mesh, "Missing vertex control");
    int failed = 0;
    for (size_t i = 0; i < sizeof(cases)/sizeof(*cases); i++) {
        enum scenario test = cases[i].test;
        U shader = read_shader(test == KERNEL ? 0x91b9 : 0x8b30, cases[i].file);
        require(shader != 0, "Control did not compile");
        U program = link_program(cases[i].label, shader, test == KERNEL ? 0 : test == POSITION ? mesh : triangle);
        require(program != 0, "Control did not link");
        glUseProgram(program);
        int ok = test == KERNEL ? dispatch(program, 0, 1) :
            test == POSITION ? transform(program, cases[i].fault) : draw(program, test, cases[i].fault);
        printf("Sensitivity %s %s\n", cases[i].label, ok ? "pass" : "fail");
        failed += !ok;
        glUseProgram(0);
        glDeleteProgram(program);
        glDeleteShader(shader);
    }
    glDeleteShader(triangle);
    glDeleteShader(mesh);
    return !failed && check_gl("Sensitivity");
}

static int run(int baseline)
{
    const struct { const char *name; U stage; enum scenario test; } cases[] = {
        {"vert.main", 0x8b31, POSITION}, {"frag.main", 0x8b30, COLORS},
        {"comp.main", 0x91b9, KERNEL}, {"spec.first", 0x91b9, COMPILE_LINK},
        {"spec.second", 0x91b9, COMPILE_LINK}, {"workgroup.left", 0x91b9, COMPILE_LINK},
        {"workgroup.right", 0x91b9, COMPILE_LINK}, {"early.split", 0x8b30, EARLY},
        {"phi.swap", 0x8b30, SWAP}, {"filters.filters", 0x8b30, FILTERS},
        {"helpers.filters", 0x8b30, FILTERS}, {"shared.filters", 0x8b30, SHARED},
        {"uniform.paint", 0x8b30, UNIFORM}, {"natural.tail", 0x91b9, NATURAL}, {"gap.tail", 0x91b9, GAP}
    };
    const char *profile = desktop ? "Glsl" : es30 ? "Es300" : "GlslEs";
    U vertex = 0;
    int passed = 0, attempted = 0, failures = 0;
    for (size_t i = 0; i < sizeof(cases)/sizeof(*cases); i++) {
        U stage = cases[i].stage;
        enum scenario test = cases[i].test;
        if (test == GAP && !desktop) continue;
        if (stage == 0x91b9 && es30) continue;
        if (baseline && test >= UNIFORM) continue;
        const char *ext = stage == 0x8b31 ? "vert" : stage == 0x8b30 ? "frag" : "comp";
        size_t length = strlen(cases[i].name) + strlen(profile) + strlen(ext) + 3;
        char *file = malloc(length);
        require(file != NULL, "Allocation failed");
        snprintf(file, length, "%s.%s.%s", cases[i].name, profile, ext);
        U shader = read_shader(stage, file);
        free(file);
        if (test < UNIFORM) { attempted++; passed += shader != 0; }
        if (!shader) {
            if (test == GAP && offset_rejected) puts("ExplicitGap unsupported-by-compiler");
            else if (!(baseline && desktop && test == KERNEL && offset_rejected)) failures++;
            continue;
        }
        if (test == POSITION) { vertex = shader; continue; }
        U program = link_program(cases[i].name, shader, stage == 0x8b30 ? vertex : 0);
        glDeleteShader(shader);
        if (!program) { failures++; continue; }
        glUseProgram(program);
        if (test == COMPILE_LINK) {
            /* The specialized examples write the same element from multiple lanes.
             * Check their contract at link time without racing a shared store. */
            int size[3] = {0};
            glGetProgramiv(program, 0x8267, size); /* GL_COMPUTE_WORK_GROUP_SIZE */
            int width = !strcmp(cases[i].name, "spec.second") ? 2 : 4;
            printf("Workgroup [%d,%d,%d] expected=[%d,1,1]\n", size[0], size[1], size[2], width);
            if (size[0] != width || size[1] != 1 || size[2] != 1 || !check_gl("Workgroup")) failures++;
        } else {
            int ok = stage == 0x91b9 ? dispatch(program, test == KERNEL ? 0 : test == NATURAL ? 8 : 16, 0) :
                draw(program, test, CLEAN);
            printf("Execute %s %s\n", cases[i].name, ok ? "pass" : "fail");
            if (!ok) failures++;
        }
        glUseProgram(0);
        glDeleteProgram(program);
    }
    if (vertex) glDeleteShader(vertex);
    if (desktop) compiler_controls();
    printf("Summary %s compiled=%d/%d failures=%d\n", profile, passed, attempted, failures);
    return check_gl("Final") && !failures && attempted == (es30 ? 7 : 12);
}

int main(int argc, char **argv)
{
    require(argc == 3 || (argc == 4 && (!strcmp(argv[3], "baseline") || !strcmp(argv[3], "sensitivity"))),
        "egl-check gl|es31|es30 mesa|angle-vulkan|angle-d3d11|android [baseline|sensitivity]");
    setvbuf(stdout, NULL, _IONBF, 0);
    desktop = !strcmp(argv[1], "gl");
    es30 = !strcmp(argv[1], "es30");
    require(desktop || es30 || !strcmp(argv[1], "es31"), "Unknown profile");
    open_context(argv[2]);
    int ok = argc == 4 && !strcmp(argv[3], "sensitivity") ? sensitivity() : run(argc == 4);
    close_context();
    return ok ? 0 : 1;
}
