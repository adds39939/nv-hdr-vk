// TrueHDR probe: loads the effect through the VFX SDK's C API, times it at several resolutions and answers
// the questions the layer depends on (input formats, changing tunables after load, rebinding the
// output, GPU memory). Plain C on purpose: it has to keep working when the C# bindings do not, so it is the
// reference for what the SDK itself does.
//
//   tools/sdk-probe/run.sh [iterations]
#define _GNU_SOURCE
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

#include "nvCVImage.h"
#include "nvVideoEffects.h"
#include "nvVFXTrueHDR.h"

#define CHECK(call)                                                                              \
  do {                                                                                           \
    NvCV_Status s_ = (call);                                                                     \
    if (s_ != NVCV_SUCCESS) {                                                                    \
      printf("  FAIL %s -> %d (%s)\n", #call, (int)s_, NvCV_GetErrorStringFromCode(s_));         \
      return (int)s_;                                                                            \
    }                                                                                            \
  } while (0)

static double now_ms(void) {
  struct timespec ts;
  clock_gettime(CLOCK_MONOTONIC, &ts);
  return ts.tv_sec * 1e3 + ts.tv_nsec / 1e6;
}

static int cmp_d(const void *a, const void *b) {
  double x = *(const double *)a, y = *(const double *)b;
  return (x > y) - (x < y);
}

// SMPTE ST 2084 EOTF: 10-bit full-range code -> nits.
static double pq_nits(unsigned code) {
  const double m1 = 2610.0 / 16384.0, m2 = 2523.0 / 4096.0 * 128.0;
  const double c1 = 3424.0 / 4096.0, c2 = 2413.0 / 4096.0 * 32.0, c3 = 2392.0 / 4096.0 * 32.0;
  double e = pow(code / 1023.0, 1.0 / m2);
  double num = e - c1;
  if (num < 0) num = 0;
  return 10000.0 * pow(num / (c2 - c3 * e), 1.0 / m1);
}

// A frame with flat patches (so the content-adaptive part has something stable to read) on a mid-grey field.
// Patches, left to right along the middle row: black, grey 64, grey 128, grey 192, white, red, green, blue.
enum { PATCHES = 8 };
static const unsigned char kPatch[PATCHES][3] = {{0, 0, 0},       {64, 64, 64},  {128, 128, 128}, {192, 192, 192},
                                                 {255, 255, 255}, {255, 0, 0},   {0, 255, 0},     {0, 0, 255}};

static void fill(unsigned char *px, int w, int h, int pitch, int bgra) {
  for (int y = 0; y < h; ++y) {
    unsigned char *row = px + (size_t)y * pitch;
    for (int x = 0; x < w; ++x) {
      unsigned char r, g, b;
      if (y > h / 3 && y < 2 * h / 3) {
        const unsigned char *p = kPatch[(x * PATCHES) / w];
        r = p[0], g = p[1], b = p[2];
      } else if (y <= h / 3) {
        r = g = b = (unsigned char)((x * 255) / (w - 1));  // grey ramp
      } else {
        unsigned v = (unsigned)(x * 7 + y * 13) & 0xff;  // busy texture
        r = (unsigned char)v, g = (unsigned char)(255 - v), b = (unsigned char)((v * 3) & 0xff);
      }
      row[x * 4 + 0] = bgra ? b : r;
      row[x * 4 + 1] = g;
      row[x * 4 + 2] = bgra ? r : b;
      row[x * 4 + 3] = 255;
    }
  }
}

static void sample(const NvCVImage *host, const char *label) {
  printf("  %-28s", label);
  for (int i = 0; i < PATCHES; ++i) {
    int x = (int)((i + 0.5) * host->width / PATCHES), y = (int)host->height / 2;
    unsigned v = *(const unsigned *)((const unsigned char *)host->pixels + (size_t)y * host->pitch + x * 4);
    unsigned r = v & 1023, g = (v >> 10) & 1023, b = (v >> 20) & 1023;
    printf(" [%4u %4u %4u|%6.1f]", r, g, b, pq_nits(g));
  }
  printf("\n");
}

static int run_case(int w, int h, int bgra, unsigned debandOff, int iters, int verbose) {
  NvVFX_Handle eff = NULL;
  CUstream stream = NULL;
  NvCVImage srcHost = {0}, srcGpu = {0}, dstGpu = {0}, dstHost = {0}, tmp = {0};
  double *t = malloc(sizeof(double) * iters), *tc = malloc(sizeof(double) * iters);

  printf("--- %dx%d %s debandingOff=%u\n", w, h, bgra ? "BGRA8" : "RGBA8", debandOff);
  CHECK(NvVFX_CreateEffect(NVVFX_FX_TRUE_HDR, &eff));
  CHECK(NvVFX_CudaStreamCreate(&stream));
  NvCVImage_PixelFormat fmt = bgra ? NVCV_BGRA : NVCV_RGBA;
  CHECK(NvCVImage_Alloc(&srcHost, w, h, fmt, NVCV_U8, NVCV_INTERLEAVED, NVCV_CPU, 32));
  CHECK(NvCVImage_Alloc(&srcGpu, w, h, fmt, NVCV_U8, NVCV_INTERLEAVED, NVCV_GPU, 32));
  CHECK(NvCVImage_Alloc(&dstGpu, w, h, NVCV_RGB10A2, NVCV_P32, NVCV_INTERLEAVED, NVCV_GPU, 32));
  CHECK(NvCVImage_Alloc(&dstHost, w, h, NVCV_RGB10A2, NVCV_P32, NVCV_INTERLEAVED, NVCV_CPU, 32));
  fill(srcHost.pixels, w, h, srcHost.pitch, bgra);
  CHECK(NvCVImage_Transfer(&srcHost, &srcGpu, 1.f, stream, &tmp));

  CHECK(NvVFX_SetImage(eff, NVVFX_INPUT_IMAGE, &srcGpu));
  CHECK(NvVFX_SetImage(eff, NVVFX_OUTPUT_IMAGE, &dstGpu));
  CHECK(NvVFX_SetCudaStream(eff, NVVFX_CUDA_STREAM, stream));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_CONTRAST, 100));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_SATURATION, 100));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_MIDDLE_GRAY, 50));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_LUMINANCE, 1000));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_DEBANDING_OFF, debandOff));

  double t0 = now_ms();
  CHECK(NvVFX_Load(eff));
  double tLoad = now_ms() - t0;

  for (int i = 0; i < 30; ++i) {  // warm-up
    CHECK(NvVFX_Run(eff, 0));
    CHECK(NvVFX_CudaStreamSynchronize(stream));
  }
  for (int i = 0; i < iters; ++i) {
    double a = now_ms();
    CHECK(NvVFX_Run(eff, 1));
    double b = now_ms();
    CHECK(NvVFX_CudaStreamSynchronize(stream));
    double c = now_ms();
    tc[i] = b - a;  // how long the call itself holds its caller
    t[i] = c - a;   // call plus GPU completion
  }
  qsort(t, iters, sizeof(double), cmp_d);
  qsort(tc, iters, sizeof(double), cmp_d);
  printf("  load %.0f ms | run+sync p50 %.3f p99 %.3f max %.3f ms | call alone (async=1) p50 %.3f p99 %.3f ms\n", tLoad,
         t[iters / 2], t[(iters * 99) / 100], t[iters - 1], tc[iters / 2], tc[(iters * 99) / 100]);

  if (verbose) {
    printf("  patches: black, g64, g128, g192, white, red, green, blue  as [R G B code | nits of G]\n");
    CHECK(NvCVImage_Transfer(&dstGpu, &dstHost, 1.f, stream, &tmp));
    CHECK(NvVFX_CudaStreamSynchronize(stream));
    sample(&dstHost, "peak 1000 mid 50 c100 s100");

    // Can the tunables change after Load, between runs (what a live menu needs)?
    static const struct { const char *name; const char *sel; unsigned v; unsigned back; } kChange[] = {
        {"peak 2000", NVVFXTRUEHDR_LUMINANCE, 2000, 1000},   {"peak 400", NVVFXTRUEHDR_LUMINANCE, 400, 1000},
        {"middle grey 100", NVVFXTRUEHDR_MIDDLE_GRAY, 100, 50}, {"middle grey 10", NVVFXTRUEHDR_MIDDLE_GRAY, 10, 50},
        {"contrast 200", NVVFXTRUEHDR_CONTRAST, 200, 100},   {"contrast 0", NVVFXTRUEHDR_CONTRAST, 0, 100},
        {"saturation 200", NVVFXTRUEHDR_SATURATION, 200, 100}, {"saturation 0", NVVFXTRUEHDR_SATURATION, 0, 100},
    };
    for (unsigned k = 0; k < sizeof kChange / sizeof kChange[0]; ++k) {
      double a = now_ms();
      NvCV_Status s = NvVFX_SetU32(eff, kChange[k].sel, kChange[k].v);
      double setMs = now_ms() - a;
      if (s != NVCV_SUCCESS) {
        printf("  %-28s set after load refused: %d (%s)\n", kChange[k].name, (int)s, NvCV_GetErrorStringFromCode(s));
        continue;
      }
      a = now_ms();
      CHECK(NvVFX_Run(eff, 0));
      CHECK(NvVFX_CudaStreamSynchronize(stream));
      double runMs = now_ms() - a;
      CHECK(NvCVImage_Transfer(&dstGpu, &dstHost, 1.f, stream, &tmp));
      CHECK(NvVFX_CudaStreamSynchronize(stream));
      char label[64];
      snprintf(label, sizeof label, "%s (set %.2f run %.2f)", kChange[k].name, setMs, runMs);
      sample(&dstHost, label);
      CHECK(NvVFX_SetU32(eff, kChange[k].sel, kChange[k].back));
    }
    // Debander toggled after load?
    NvCV_Status s = NvVFX_SetU32(eff, NVVFXTRUEHDR_DEBANDING_OFF, !debandOff);
    double a = now_ms();
    NvCV_Status r = (s == NVCV_SUCCESS) ? NvVFX_Run(eff, 0) : s;
    if (r == NVCV_SUCCESS) NvVFX_CudaStreamSynchronize(stream);
    printf("  toggle DebandingOff after load: set=%d run=%d (%.2f ms for that run)\n", (int)s, (int)r, now_ms() - a);

    // Rebind the output image after load (what writing straight into a presentation image needs).
    NvCVImage dst2 = {0};
    CHECK(NvCVImage_Alloc(&dst2, w, h, NVCV_RGB10A2, NVCV_P32, NVCV_INTERLEAVED, NVCV_GPU, 32));
    s = NvVFX_SetImage(eff, NVVFX_OUTPUT_IMAGE, &dst2);
    r = (s == NVCV_SUCCESS) ? NvVFX_Run(eff, 0) : s;
    if (r == NVCV_SUCCESS) NvVFX_CudaStreamSynchronize(stream);
    printf("  rebind output image after load: set=%d run=%d\n", (int)s, (int)r);
    NvVFX_SetImage(eff, NVVFX_OUTPUT_IMAGE, &dstGpu);
    NvCVImage_Dealloc(&dst2);
  }

  fflush(stdout);
  {
    char cmd[256];
    snprintf(cmd, sizeof cmd, "nvidia-smi --query-compute-apps=pid,used_memory --format=csv,noheader | grep '^%d,' | sed 's/^/  gpu memory, this process (pid, used): /'", (int)getpid());
    (void)!system(cmd);
  }

  NvVFX_DestroyEffect(eff);
  NvCVImage_Dealloc(&srcHost), NvCVImage_Dealloc(&srcGpu), NvCVImage_Dealloc(&dstGpu), NvCVImage_Dealloc(&dstHost),
      NvCVImage_Dealloc(&tmp);
  NvVFX_CudaStreamDestroy(stream);
  free(t), free(tc);
  return 0;
}

// --dump: one conversion of the probe frame with the default tunables, written as the raw picture (width x height
// little-endian 32-bit words, rows top to bottom, no padding). The C# bindings' tests compare their output with
// this file bit for bit.
static int dump(int w, int h, unsigned debandOff, const char *path) {
  NvVFX_Handle eff = NULL;
  CUstream stream = NULL;
  NvCVImage srcHost = {0}, srcGpu = {0}, dstGpu = {0}, dstHost = {0}, tmp = {0};
  CHECK(NvVFX_CreateEffect(NVVFX_FX_TRUE_HDR, &eff));
  CHECK(NvVFX_CudaStreamCreate(&stream));
  CHECK(NvCVImage_Alloc(&srcHost, w, h, NVCV_RGBA, NVCV_U8, NVCV_INTERLEAVED, NVCV_CPU, 32));
  CHECK(NvCVImage_Alloc(&srcGpu, w, h, NVCV_RGBA, NVCV_U8, NVCV_INTERLEAVED, NVCV_GPU, 32));
  CHECK(NvCVImage_Alloc(&dstGpu, w, h, NVCV_RGB10A2, NVCV_P32, NVCV_INTERLEAVED, NVCV_GPU, 32));
  CHECK(NvCVImage_Alloc(&dstHost, w, h, NVCV_RGB10A2, NVCV_P32, NVCV_INTERLEAVED, NVCV_CPU, 32));
  fill(srcHost.pixels, w, h, srcHost.pitch, 0);
  CHECK(NvCVImage_Transfer(&srcHost, &srcGpu, 1.f, stream, &tmp));
  CHECK(NvVFX_SetImage(eff, NVVFX_INPUT_IMAGE, &srcGpu));
  CHECK(NvVFX_SetImage(eff, NVVFX_OUTPUT_IMAGE, &dstGpu));
  CHECK(NvVFX_SetCudaStream(eff, NVVFX_CUDA_STREAM, stream));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_CONTRAST, 100));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_SATURATION, 100));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_MIDDLE_GRAY, 50));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_LUMINANCE, 1000));
  CHECK(NvVFX_SetU32(eff, NVVFXTRUEHDR_DEBANDING_OFF, debandOff));
  CHECK(NvVFX_Load(eff));
  CHECK(NvVFX_Run(eff, 0));
  CHECK(NvVFX_CudaStreamSynchronize(stream));
  CHECK(NvCVImage_Transfer(&dstGpu, &dstHost, 1.f, stream, &tmp));
  CHECK(NvVFX_CudaStreamSynchronize(stream));
  FILE *f = fopen(path, "wb");
  if (!f) {
    printf("  FAIL cannot write %s\n", path);
    return 1;
  }
  for (int y = 0; y < h; ++y) fwrite((const unsigned char *)dstHost.pixels + (size_t)y * dstHost.pitch, 4, (size_t)w, f);
  if (fclose(f) != 0) return 1;
  NvVFX_DestroyEffect(eff);
  NvCVImage_Dealloc(&srcHost), NvCVImage_Dealloc(&srcGpu), NvCVImage_Dealloc(&dstGpu), NvCVImage_Dealloc(&dstHost);
  NvCVImage_Dealloc(&tmp);
  NvVFX_CudaStreamDestroy(stream);
  printf("dumped %dx%d debandingOff=%u to %s\n", w, h, debandOff, path);
  return 0;
}

int main(int argc, char **argv) {
  if (argc > 1 && strcmp(argv[1], "--dump") == 0) {
    if (argc != 6 || atoi(argv[2]) < 16 || atoi(argv[3]) < 16) {
      fprintf(stderr, "usage: truehdr_probe --dump <width> <height> <debanding off: 0|1> <file>\n");
      return 2;
    }
    NvVFX_ConfigureLogger(NVCV_LOG_ERROR, "stderr", NULL, NULL);
    return dump(atoi(argv[2]), atoi(argv[3]), (unsigned)atoi(argv[4]) != 0, argv[5]);
  }
  int iters = argc > 1 ? atoi(argv[1]) : 300;
  unsigned ver = 0;
  NvVFX_GetVersion(&ver);
  printf("VFX SDK version %u.%u.%u.%u, TrueHDR header %s\n", ver >> 24, (ver >> 16) & 255, (ver >> 8) & 255, ver & 255,
         NVVFXTRUEHDR_VERSION);
  NvVFX_ConfigureLogger(NVCV_LOG_ERROR, "stderr", NULL, NULL);

  static const int kRes[][2] = {{1920, 1080}, {2560, 1440}, {3840, 2160}};
  int first = 1;
  for (unsigned i = 0; i < 3; ++i)
    for (unsigned off = 0; off < 2; ++off) {
      run_case(kRes[i][0], kRes[i][1], 0, off, iters, first);
      first = 0;
    }
  run_case(3840, 2160, 1, 0, iters, 0);  // does the effect take BGRA8 directly?
  run_case(2560, 1080, 0, 0, iters, 0);  // ultrawide / non-16:9
  run_case(1366, 768, 0, 0, iters, 0);   // odd size
  return 0;
}
