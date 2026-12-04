// A stand-in for the Vulkan loader, for the layer alone: no GPU, no display, no Vulkan library.
//
// It opens libVkLayer_nvhdrvk.so the way the loader does, hands it a chain whose "next layer" is a set of functions
// in this file, and reports what it sees as key=value lines: the library's load time and memory, the signal handlers
// the .NET runtime installs and whether they pass a fault on, what a present costs through the layer measured from
// outside it, create/destroy cycles with dlclose, threads, and fork. tests/NvHdrVk.Layer.Tests runs it and checks the
// lines.
//
// Build: tools/layer-harness/build.sh    Run: harness <path to libVkLayer_nvhdrvk.so> [section ...]
#define _GNU_SOURCE
#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <pthread.h>
#include <setjmp.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

#include <vulkan/vulkan.h>
#include <vulkan/vk_layer.h>

static int failures;
#define CHECK(condition, ...) \
    do { if (!(condition)) { failures++; printf("FAIL %s:%d: ", __func__, __LINE__); printf(__VA_ARGS__); printf("\n"); } } while (0)

// ---------------------------------------------------------------------------------------------------------------
// The chain below the layer.

// Every dispatchable handle starts with a pointer to its dispatch table; handles of one device share it. The second
// word says what kind of handle it is, so that a lookup asked with the wrong kind is noticed (the real loader
// answers one with NULL or a crash).
enum { INSTANCE_KIND = 0x494E5354, DEVICE_KIND = 0x44455643, CHILD_KIND = 0x4348494C };
typedef struct FakeInstance { void *dispatch; long kind; void *table[2]; } FakeInstance;
typedef struct FakePhysicalDevice { void *dispatch; long kind; FakeInstance *instance; } FakePhysicalDevice;
typedef struct FakeDevice { void *dispatch; long kind; void *table[2]; long presents; } FakeDevice;
typedef struct FakeQueue { void *dispatch; long kind; FakeDevice *device; } FakeQueue;

static int swapchain_enabled = 1;   // 0: the chain has no swapchain functions, as when VK_KHR_swapchain is off
static long instances_created, instances_destroyed, devices_created, devices_destroyed, unexpected_calls, wrong_handle_lookups;

static VKAPI_ATTR VkResult VKAPI_CALL fake_CreateInstance(const VkInstanceCreateInfo *info, const VkAllocationCallbacks *allocator, VkInstance *out)
{
    (void)info; (void)allocator;
    FakeInstance *instance = calloc(1, sizeof *instance);
    instance->dispatch = instance->table;
    instance->kind = INSTANCE_KIND;
    *out = (VkInstance)instance;
    __atomic_add_fetch(&instances_created, 1, __ATOMIC_RELAXED);
    return VK_SUCCESS;
}

static VKAPI_ATTR void VKAPI_CALL fake_DestroyInstance(VkInstance instance, const VkAllocationCallbacks *allocator)
{
    (void)allocator;
    ((FakeInstance *)instance)->kind = 0;
    free(instance);
    __atomic_add_fetch(&instances_destroyed, 1, __ATOMIC_RELAXED);
}

static VKAPI_ATTR VkResult VKAPI_CALL fake_CreateDevice(VkPhysicalDevice physical, const VkDeviceCreateInfo *info, const VkAllocationCallbacks *allocator, VkDevice *out)
{
    (void)physical; (void)info; (void)allocator;
    FakeDevice *device = calloc(1, sizeof *device);
    device->dispatch = device->table;
    device->kind = DEVICE_KIND;
    *out = (VkDevice)device;
    __atomic_add_fetch(&devices_created, 1, __ATOMIC_RELAXED);
    return VK_SUCCESS;
}

static VKAPI_ATTR void VKAPI_CALL fake_DestroyDevice(VkDevice device, const VkAllocationCallbacks *allocator)
{
    (void)allocator;
    ((FakeDevice *)device)->kind = 0;
    free(device);
    __atomic_add_fetch(&devices_destroyed, 1, __ATOMIC_RELAXED);
}

static VKAPI_ATTR VkResult VKAPI_CALL fake_QueuePresentKHR(VkQueue queue, const VkPresentInfoKHR *info)
{
    (void)info;
    ((FakeQueue *)queue)->device->presents++;
    return VK_SUBOPTIMAL_KHR;   // an unusual success code, to see that the layer returns what the chain returned
}

static VKAPI_ATTR VkResult VKAPI_CALL fake_EnumerateDeviceExtensionProperties(VkPhysicalDevice physical, const char *layer, uint32_t *count, VkExtensionProperties *properties)
{
    (void)physical; (void)layer; (void)properties;
    *count = 42;
    return VK_SUCCESS;
}

// Any function the layer looks up but must not call in this phase.
static VKAPI_ATTR void VKAPI_CALL fake_unexpected(void)
{
    __atomic_add_fetch(&unexpected_calls, 1, __ATOMIC_RELAXED);
}

static int is_swapchain_function(const char *name)
{
    return strstr(name, "Swapchain") != NULL || strcmp(name, "vkQueuePresentKHR") == 0 || strcmp(name, "vkAcquireNextImageKHR") == 0;
}

static PFN_vkVoidFunction fake_device_function(const char *name);

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL fake_GetDeviceProcAddr(VkDevice device, const char *name)
{
    if (device == NULL || ((FakeDevice *)device)->kind != DEVICE_KIND) { __atomic_add_fetch(&wrong_handle_lookups, 1, __ATOMIC_RELAXED); return NULL; }
    return fake_device_function(name);
}

static PFN_vkVoidFunction fake_device_function(const char *name)
{
    if (strcmp(name, "vkDestroyDevice") == 0) return (PFN_vkVoidFunction)fake_DestroyDevice;
    if (strcmp(name, "vkGetDeviceProcAddr") == 0) return (PFN_vkVoidFunction)fake_GetDeviceProcAddr;
    if (strcmp(name, "vkNoSuchFunction") == 0) return NULL;
    if (is_swapchain_function(name)) return !swapchain_enabled ? NULL : strcmp(name, "vkQueuePresentKHR") == 0 ? (PFN_vkVoidFunction)fake_QueuePresentKHR : (PFN_vkVoidFunction)fake_unexpected;
    return (PFN_vkVoidFunction)fake_unexpected;
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL fake_GetInstanceProcAddr(VkInstance instance, const char *name)
{
    if (instance == NULL) {
        // What the loader's end of the chain answers without an instance, and nothing else.
        if (strcmp(name, "vkCreateInstance") == 0) return (PFN_vkVoidFunction)fake_CreateInstance;
        if (strcmp(name, "vkCreateDevice") == 0) return (PFN_vkVoidFunction)fake_CreateDevice;
        if (strcmp(name, "vkGetInstanceProcAddr") == 0) return (PFN_vkVoidFunction)fake_GetInstanceProcAddr;
        return NULL;
    }
    if (((FakeInstance *)instance)->kind != INSTANCE_KIND) { __atomic_add_fetch(&wrong_handle_lookups, 1, __ATOMIC_RELAXED); return NULL; }
    if (strcmp(name, "vkCreateInstance") == 0) return (PFN_vkVoidFunction)fake_CreateInstance;
    if (strcmp(name, "vkDestroyInstance") == 0) return (PFN_vkVoidFunction)fake_DestroyInstance;
    if (strcmp(name, "vkCreateDevice") == 0) return (PFN_vkVoidFunction)fake_CreateDevice;
    if (strcmp(name, "vkGetInstanceProcAddr") == 0) return (PFN_vkVoidFunction)fake_GetInstanceProcAddr;
    if (strcmp(name, "vkEnumerateDeviceExtensionProperties") == 0) return (PFN_vkVoidFunction)fake_EnumerateDeviceExtensionProperties;
    return fake_device_function(name);
}

// ---------------------------------------------------------------------------------------------------------------
// The layer, opened the way the loader opens it.

typedef struct Layer {
    void *library;
    PFN_vkGetInstanceProcAddr get_instance_proc_addr;
    PFN_vkGetDeviceProcAddr get_device_proc_addr;
} Layer;

typedef VkResult (VKAPI_PTR *PFN_negotiate)(VkNegotiateLayerInterface *);

static int open_layer(const char *path, Layer *layer)
{
    memset(layer, 0, sizeof *layer);
    layer->library = dlopen(path, RTLD_LAZY | RTLD_LOCAL);   // the loader's flags
    if (layer->library == NULL) { printf("FAIL dlopen: %s\n", dlerror()); failures++; return 0; }
    PFN_negotiate negotiate = (PFN_negotiate)dlsym(layer->library, "vkNegotiateLoaderLayerInterfaceVersion");
    if (negotiate == NULL) { printf("FAIL no negotiate export\n"); failures++; return 0; }
    VkNegotiateLayerInterface interface = { .sType = LAYER_NEGOTIATE_INTERFACE_STRUCT, .loaderLayerInterfaceVersion = CURRENT_LOADER_LAYER_INTERFACE_VERSION };
    VkResult result = negotiate(&interface);
    CHECK(result == VK_SUCCESS, "negotiate returned %d", result);
    CHECK(interface.loaderLayerInterfaceVersion == 2, "interface version %u", interface.loaderLayerInterfaceVersion);
    CHECK(interface.pfnGetInstanceProcAddr != NULL && interface.pfnGetDeviceProcAddr != NULL, "GetProcAddr not filled in");
    CHECK(interface.pfnGetPhysicalDeviceProcAddr == NULL, "GetPhysicalDeviceProcAddr filled in");
    layer->get_instance_proc_addr = interface.pfnGetInstanceProcAddr;
    layer->get_device_proc_addr = interface.pfnGetDeviceProcAddr;
    return result == VK_SUCCESS;
}

typedef struct Session {
    VkInstance instance;
    FakePhysicalDevice physical;
    VkDevice device;
    FakeQueue queue;
    PFN_vkQueuePresentKHR present;
} Session;

static int create_instance(const Layer *layer, Session *s)
{
    VkLayerInstanceLink below = { .pNext = NULL, .pfnNextGetInstanceProcAddr = fake_GetInstanceProcAddr };
    VkLayerInstanceCreateInfo other = { .sType = VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO, .function = VK_LOADER_DATA_CALLBACK };
    VkLayerInstanceCreateInfo chain = { .sType = VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO, .pNext = &other, .function = VK_LAYER_LINK_INFO, .u.pLayerInfo = &below };
    VkInstanceCreateInfo info = { .sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pNext = &chain };
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)layer->get_instance_proc_addr(NULL, "vkCreateInstance");
    if (create == NULL) { printf("FAIL no vkCreateInstance from the layer\n"); failures++; return 0; }
    VkResult result = create(&info, NULL, &s->instance);
    CHECK(result == VK_SUCCESS, "vkCreateInstance returned %d", result);
    CHECK(chain.u.pLayerInfo == NULL, "the layer did not move the chain on");
    if (result != VK_SUCCESS || s->instance == NULL) return 0;
    s->physical.dispatch = ((FakeInstance *)s->instance)->dispatch;
    s->physical.kind = CHILD_KIND;
    s->physical.instance = (FakeInstance *)s->instance;
    return 1;
}

static int create_device(const Layer *layer, Session *s)
{
    VkLayerDeviceLink below = { .pNext = NULL, .pfnNextGetInstanceProcAddr = fake_GetInstanceProcAddr, .pfnNextGetDeviceProcAddr = fake_GetDeviceProcAddr };
    VkLayerDeviceCreateInfo chain = { .sType = VK_STRUCTURE_TYPE_LOADER_DEVICE_CREATE_INFO, .function = VK_LAYER_LINK_INFO, .u.pLayerInfo = &below };
    VkDeviceCreateInfo info = { .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .pNext = &chain };
    PFN_vkCreateDevice create = (PFN_vkCreateDevice)layer->get_instance_proc_addr(s->instance, "vkCreateDevice");
    if (create == NULL) { printf("FAIL no vkCreateDevice from the layer\n"); failures++; return 0; }
    VkResult result = create((VkPhysicalDevice)&s->physical, &info, NULL, &s->device);
    CHECK(result == VK_SUCCESS, "vkCreateDevice returned %d", result);
    CHECK(chain.u.pLayerInfo == NULL, "the layer did not move the device chain on");
    if (result != VK_SUCCESS || s->device == NULL) return 0;
    s->queue.dispatch = ((FakeDevice *)s->device)->dispatch;   // what the loader does in vkGetDeviceQueue
    s->queue.kind = CHILD_KIND;
    s->queue.device = (FakeDevice *)s->device;
    s->present = (PFN_vkQueuePresentKHR)layer->get_device_proc_addr(s->device, "vkQueuePresentKHR");
    return result == VK_SUCCESS;
}

static void destroy_device(const Layer *layer, Session *s)
{
    PFN_vkDestroyDevice destroy = (PFN_vkDestroyDevice)layer->get_device_proc_addr(s->device, "vkDestroyDevice");
    if (destroy == NULL) { printf("FAIL no vkDestroyDevice from the layer\n"); failures++; return; }
    destroy(s->device, NULL);
    s->device = NULL;
}

static void destroy_instance(const Layer *layer, Session *s)
{
    PFN_vkDestroyInstance destroy = (PFN_vkDestroyInstance)layer->get_instance_proc_addr(s->instance, "vkDestroyInstance");
    if (destroy == NULL) { printf("FAIL no vkDestroyInstance from the layer\n"); failures++; return; }
    destroy(s->instance, NULL);
    s->instance = NULL;
}

// ---------------------------------------------------------------------------------------------------------------
// Measuring.

static uint64_t now_ns(void)
{
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000000ull + (uint64_t)t.tv_nsec;
}

static long statm_pages(int field)   // 0 size, 1 resident
{
    long values[2] = { 0, 0 };
    FILE *f = fopen("/proc/self/statm", "r");
    if (f != NULL) { if (fscanf(f, "%ld %ld", &values[0], &values[1]) != 2) values[0] = values[1] = 0; fclose(f); }
    return values[field];
}

static long resident_kb(void) { return statm_pages(1) * (sysconf(_SC_PAGESIZE) / 1024); }
static long virtual_kb(void) { return statm_pages(0) * (sysconf(_SC_PAGESIZE) / 1024); }

static int thread_count(void)
{
    int n = 0;
    DIR *d = opendir("/proc/self/task");
    if (d == NULL) return -1;
    for (struct dirent *e; (e = readdir(d)) != NULL;) if (e->d_name[0] != '.') n++;
    closedir(d);
    return n;
}

static int is_mapped(const char *needle)
{
    char line[1024];
    int found = 0;
    FILE *f = fopen("/proc/self/maps", "r");
    if (f == NULL) return -1;
    while (fgets(line, sizeof line, f) != NULL) if (strstr(line, needle) != NULL) { found = 1; break; }
    fclose(f);
    return found;
}

static int compare_u32(const void *a, const void *b)
{
    uint32_t x = *(const uint32_t *)a, y = *(const uint32_t *)b;
    return x < y ? -1 : x > y;
}

static void percentiles(const char *prefix, uint32_t *samples, size_t n)
{
    qsort(samples, n, sizeof *samples, compare_u32);
    printf("%s_p50_ns=%u\n%s_p99_ns=%u\n%s_p999_ns=%u\n%s_max_ns=%u\n", prefix, samples[n / 2], prefix, samples[n * 99 / 100], prefix, samples[n * 999 / 1000], prefix, samples[n - 1]);
}

// ---------------------------------------------------------------------------------------------------------------
// Signals.

#define SIGNALS 65
static struct sigaction handlers_before[SIGNALS];

static void snapshot_signals(struct sigaction *out)
{
    for (int s = 1; s < SIGNALS; s++) if (sigaction(s, NULL, &out[s]) != 0) memset(&out[s], 0, sizeof out[s]);
}

static void report_signal_changes(const char *when, const struct sigaction *before)
{
    struct sigaction now[SIGNALS];
    snapshot_signals(now);
    int changed = 0;
    for (int s = 1; s < SIGNALS; s++)
    {
        if (now[s].sa_sigaction == before[s].sa_sigaction && now[s].sa_flags == before[s].sa_flags) continue;
        Dl_info where;
        const char *module = "?";
        if ((void *)now[s].sa_sigaction == (void *)SIG_DFL) module = "SIG_DFL";
        else if ((void *)now[s].sa_sigaction == (void *)SIG_IGN) module = "SIG_IGN";
        else if (dladdr((void *)now[s].sa_sigaction, &where) != 0 && where.dli_fname != NULL) module = strrchr(where.dli_fname, '/') != NULL ? strrchr(where.dli_fname, '/') + 1 : where.dli_fname;
        const char *name = s >= SIGRTMIN ? "SIGRT" : sigabbrev_np(s);
        printf("signal_%s=%d name=%s%s", when, s, s >= SIGRTMIN ? "SIGRTMIN+" : "SIG", name == NULL ? "?" : s >= SIGRTMIN ? "" : name);
        if (s >= SIGRTMIN) printf("%d", s - SIGRTMIN);
        printf(" handler_in=%s blocks=", module);
        int blocked = 0;
        for (int other = 1; other < SIGNALS; other++) if (sigismember(&now[s].sa_mask, other) == 1) blocked++;
        if (blocked == 0) printf("nothing");
        else if (blocked >= SIGNALS - 4) printf("everything");
        else for (int other = 1; other < SIGNALS; other++) if (sigismember(&now[s].sa_mask, other) == 1) printf("%d,", other);
        printf(" flags=%s%s%s%s%s\n",
            now[s].sa_flags & SA_SIGINFO ? "SA_SIGINFO " : "", now[s].sa_flags & SA_ONSTACK ? "SA_ONSTACK " : "",
            now[s].sa_flags & SA_RESTART ? "SA_RESTART " : "", now[s].sa_flags & SA_NODEFER ? "SA_NODEFER " : "",
            now[s].sa_flags & SA_RESETHAND ? "SA_RESETHAND " : "");
        changed++;
    }
    printf("signals_changed_%s=%d\n", when, changed);
}

// A handler of the host's own, in place before the layer loads, as a game's or Wine's would be.
static sigjmp_buf fault_jump;
static volatile sig_atomic_t host_handler_calls;
static volatile sig_atomic_t host_handler_on_alternate_stack;
static char alternate_stack[64 * 1024];

static void host_fault_handler(int signal, siginfo_t *info, void *context)
{
    (void)signal; (void)info; (void)context;
    char here;
    host_handler_calls++;
    host_handler_on_alternate_stack = &here >= alternate_stack && &here < alternate_stack + sizeof alternate_stack;
    siglongjmp(fault_jump, 1);
}

static void install_host_fault_handler(void)
{
    struct sigaction action;
    memset(&action, 0, sizeof action);
    action.sa_sigaction = host_fault_handler;
    action.sa_flags = SA_SIGINFO | SA_ONSTACK;
    sigemptyset(&action.sa_mask);
    sigaction(SIGSEGV, &action, NULL);
    sigaction(SIGFPE, &action, NULL);
    sigaction(SIGBUS, &action, NULL);
    sigaction(SIGILL, &action, NULL);
}

static volatile int *volatile unmapped_address = (volatile int *)8;   // through a variable, so the compiler does not see the fault

static int fault_reaches_host(int kind)
{
    int before = host_handler_calls;
    if (sigsetjmp(fault_jump, 1) == 0)
    {
        if (kind == 0) { *unmapped_address = 1; }
        else { volatile int zero = 0, hundred = 100; volatile int result = hundred / zero; (void)result; }
    }
    return host_handler_calls == before + 1;
}

// ---------------------------------------------------------------------------------------------------------------
// Sections.

static void section_load(const char *path, Layer *layer)
{
    struct sigaction before[SIGNALS];
    snapshot_signals(before);
    memcpy(handlers_before, before, sizeof before);
    long resident = resident_kb(), size = virtual_kb();
    int threads = thread_count();
    uint64_t start = now_ns();
    void *library = dlopen(path, RTLD_LAZY | RTLD_LOCAL);
    uint64_t opened = now_ns();
    if (library == NULL) { printf("FAIL dlopen: %s\n", dlerror()); failures++; return; }
    printf("dlopen_us=%llu\n", (unsigned long long)(opened - start) / 1000);
    printf("after_dlopen_resident_kb=%ld\nafter_dlopen_virtual_kb=%ld\nafter_dlopen_threads=%d\n", resident_kb() - resident, virtual_kb() - size, thread_count() - threads);
    report_signal_changes("after_dlopen", before);
    dlclose(library);   // the reference open_layer takes below is the one that is kept

    start = now_ns();
    if (!open_layer(path, layer)) return;
    printf("negotiate_us=%llu\n", (unsigned long long)(now_ns() - start) / 1000);

    Session s = { 0 };
    start = now_ns();
    if (!create_instance(layer, &s)) return;
    printf("first_create_instance_us=%llu\n", (unsigned long long)(now_ns() - start) / 1000);
    start = now_ns();
    if (!create_device(layer, &s)) return;
    printf("first_create_device_us=%llu\n", (unsigned long long)(now_ns() - start) / 1000);
    VkPresentInfoKHR info = { .sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
    start = now_ns();
    VkResult result = s.present((VkQueue)&s.queue, &info);
    printf("first_present_us=%llu\n", (unsigned long long)(now_ns() - start) / 1000);
    CHECK(result == VK_SUBOPTIMAL_KHR, "present returned %d, not what the chain returned", result);
    usleep(300 * 1000);   // anything the layer or its runtime starts late is counted too
    printf("running_resident_kb=%ld\nrunning_virtual_kb=%ld\nrunning_threads=%d\n", resident_kb() - resident, virtual_kb() - size, thread_count() - threads);
    report_signal_changes("after_start", before);
    destroy_device(layer, &s);
    destroy_instance(layer, &s);
}

static void section_functions(const Layer *layer)
{
    Session s = { 0 };
    if (!create_instance(layer, &s)) return;

    // What the layer takes, it returns its own function for; anything else is the chain's, untouched.
    // vkCreateDevice is answered without an instance too: layers above this one (vkBasalt, RTSS, the sample layer)
    // fetch the next link's that way and call the result unchecked.
    CHECK(layer->get_instance_proc_addr(NULL, "vkCreateDevice") != NULL, "vkCreateDevice was not offered without an instance");
    CHECK(layer->get_instance_proc_addr(NULL, "vkCreateDevice") == layer->get_instance_proc_addr(s.instance, "vkCreateDevice"), "vkCreateDevice without an instance is another function");
    CHECK(layer->get_instance_proc_addr(NULL, "vkDestroyInstance") == NULL, "an instance function was offered without an instance");
    // An empty name is passed down as it is and answered as the chain answers it.
    CHECK(layer->get_instance_proc_addr(s.instance, "") == (PFN_vkVoidFunction)fake_unexpected, "an empty name with an instance was not passed down");
    CHECK(layer->get_instance_proc_addr(NULL, "vkEnumerateInstanceLayerProperties") != NULL, "no vkEnumerateInstanceLayerProperties");
    CHECK(layer->get_instance_proc_addr(s.instance, "vkDestroyInstance") != (PFN_vkVoidFunction)fake_DestroyInstance, "vkDestroyInstance not taken");
    CHECK(layer->get_instance_proc_addr(s.instance, "vkCreateDevice") != (PFN_vkVoidFunction)fake_CreateDevice, "vkCreateDevice not taken");
    CHECK(layer->get_instance_proc_addr(s.instance, "vkEnumeratePhysicalDevices") == (PFN_vkVoidFunction)fake_unexpected, "a function the layer does not take was not the chain's");
    CHECK(layer->get_instance_proc_addr(s.instance, "vkNoSuchFunction") == NULL, "an unknown function was offered");
    CHECK(layer->get_instance_proc_addr(s.instance, "vkGetInstanceProcAddr") == (PFN_vkVoidFunction)layer->get_instance_proc_addr, "vkGetInstanceProcAddr is not the layer's");

    uint32_t count = 7;
    VkLayerProperties properties[2];
    memset(properties, 0xee, sizeof properties);
    PFN_vkEnumerateInstanceLayerProperties layers = (PFN_vkEnumerateInstanceLayerProperties)layer->get_instance_proc_addr(NULL, "vkEnumerateInstanceLayerProperties");
    CHECK(layers(&count, NULL) == VK_SUCCESS && count == 1, "layer count %u", count);
    count = 2;
    CHECK(layers(&count, properties) == VK_SUCCESS && count == 1, "layer properties count %u", count);
    CHECK(strcmp(properties[0].layerName, "VK_LAYER_NVHDRVK_sdr_to_hdr") == 0, "layer name '%s'", properties[0].layerName);
    CHECK(VK_API_VERSION_MAJOR(properties[0].specVersion) == 1 && VK_API_VERSION_MINOR(properties[0].specVersion) == 4, "spec version %u", properties[0].specVersion);
    CHECK(properties[0].implementationVersion == 1 && properties[0].description[0] == 'n', "implementation %u, description '%s'", properties[0].implementationVersion, properties[0].description);
    CHECK((unsigned char)properties[1].layerName[0] == 0xee, "wrote past the one element");
    count = 0;
    CHECK(layers(&count, properties) == VK_INCOMPLETE, "no room should be VK_INCOMPLETE");
    printf("layer_name=%s\n", properties[0].layerName);

    PFN_vkEnumerateInstanceExtensionProperties extensions = (PFN_vkEnumerateInstanceExtensionProperties)layer->get_instance_proc_addr(NULL, "vkEnumerateInstanceExtensionProperties");
    count = 7;
    CHECK(extensions("VK_LAYER_NVHDRVK_sdr_to_hdr", &count, NULL) == VK_SUCCESS && count == 0, "own instance extensions %u", count);
    CHECK(extensions("VK_LAYER_other", &count, NULL) == VK_ERROR_LAYER_NOT_PRESENT, "another layer's extensions answered");
    CHECK(extensions(NULL, &count, NULL) == VK_ERROR_LAYER_NOT_PRESENT, "the implementation's extensions answered");

    PFN_vkEnumerateDeviceExtensionProperties device_extensions = (PFN_vkEnumerateDeviceExtensionProperties)layer->get_instance_proc_addr(s.instance, "vkEnumerateDeviceExtensionProperties");
    count = 7;
    CHECK(device_extensions((VkPhysicalDevice)&s.physical, "VK_LAYER_NVHDRVK_sdr_to_hdr", &count, NULL) == VK_SUCCESS && count == 0, "own device extensions %u", count);
    CHECK(device_extensions((VkPhysicalDevice)&s.physical, NULL, &count, NULL) == VK_SUCCESS && count == 42, "the chain's device extensions were not passed on: %u", count);

    if (create_device(layer, &s))
    {
        CHECK(s.present != NULL && s.present != fake_QueuePresentKHR, "vkQueuePresentKHR not taken");
        CHECK(layer->get_device_proc_addr(s.device, "vkQueuePresentKHR") == layer->get_instance_proc_addr(s.instance, "vkQueuePresentKHR"), "the two GetProcAddrs disagree about vkQueuePresentKHR");
        CHECK(layer->get_device_proc_addr(s.device, "vkQueueSubmit") == (PFN_vkVoidFunction)fake_unexpected, "vkQueueSubmit is not the chain's");
        CHECK(layer->get_device_proc_addr(s.device, "vkNoSuchFunction") == NULL, "an unknown device function was offered");
        CHECK(layer->get_device_proc_addr(s.device, "") == (PFN_vkVoidFunction)fake_unexpected, "an empty name with a device was not passed down");
        CHECK(layer->get_device_proc_addr(s.device, "vkGetDeviceProcAddr") == (PFN_vkVoidFunction)layer->get_device_proc_addr, "vkGetDeviceProcAddr is not the layer's");
        VkPresentInfoKHR info = { .sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
        for (int i = 0; i < 100; i++) CHECK(s.present((VkQueue)&s.queue, &info) == VK_SUBOPTIMAL_KHR, "present %d", i);
        CHECK(s.queue.device->presents == 100, "the chain saw %ld presents of 100", s.queue.device->presents);
        destroy_device(layer, &s);
    }

    // A device without VK_KHR_swapchain: the layer must not offer a present function the chain does not have.
    swapchain_enabled = 0;
    if (create_device(layer, &s))
    {
        CHECK(s.present == NULL, "vkQueuePresentKHR offered although the chain has none");
        CHECK(layer->get_instance_proc_addr(s.instance, "vkQueuePresentKHR") == NULL, "vkQueuePresentKHR offered through the instance although the chain has none");
        destroy_device(layer, &s);
    }
    swapchain_enabled = 1;

    destroy_instance(layer, &s);
    CHECK(unexpected_calls == 0, "the layer called %ld functions it only had to look up", unexpected_calls);
    printf("functions_checked=1\n");
}

static void section_signals(const Layer *layer)
{
    // The runtime is running by now. A fault in code that is not the layer's must still reach the handler that was
    // there before it, on the alternate stack that handler asked for.
    stack_t stack = { .ss_sp = alternate_stack, .ss_size = sizeof alternate_stack }, current;
    sigaltstack(&stack, NULL);
    printf("segv_reaches_previous_handler=%d\n", fault_reaches_host(0));
    printf("segv_previous_handler_on_alternate_stack=%d\n", (int)host_handler_on_alternate_stack);
    printf("fpe_reaches_previous_handler=%d\n", fault_reaches_host(1));

    // And a thread's own alternate stack is left alone by calls into the layer.
    Session s = { 0 };
    if (create_instance(layer, &s) && create_device(layer, &s))
    {
        VkPresentInfoKHR info = { .sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
        for (int i = 0; i < 100; i++) s.present((VkQueue)&s.queue, &info);
        sigaltstack(NULL, &current);
        printf("alternate_stack_kept=%d\n", current.ss_sp == (void *)alternate_stack && current.ss_size == sizeof alternate_stack);

        // The other order: a handler installed after the runtime's, replacing it (Wine does this when a thread
        // starts). The layer has to go on working, collections included.
        install_host_fault_handler();
        for (int i = 0; i < 2000; i++) s.present((VkQueue)&s.queue, &info);
        printf("works_after_handlers_replaced=%d\n", s.queue.device->presents == 2100);
        printf("segv_reaches_replacing_handler=%d\n", fault_reaches_host(0));
        destroy_device(layer, &s);
        destroy_instance(layer, &s);
    }
}

static void section_overhead(const Layer *layer)
{
    enum { N = 1000000, WARM = 20000 };
    Session s = { 0 };
    if (!create_instance(layer, &s) || !create_device(layer, &s)) return;
    VkPresentInfoKHR info = { .sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
    uint32_t *samples = malloc(N * sizeof *samples);
    volatile PFN_vkQueuePresentKHR direct = fake_QueuePresentKHR, through = s.present;

    for (int i = 0; i < WARM; i++) { direct((VkQueue)&s.queue, &info); through((VkQueue)&s.queue, &info); }

    // Each call timed on its own: both columns carry the cost of the two clock readings.
    for (int i = 0; i < N; i++) { uint64_t t = now_ns(); direct((VkQueue)&s.queue, &info); samples[i] = (uint32_t)(now_ns() - t); }
    percentiles("direct", samples, N);
    for (int i = 0; i < N; i++) { uint64_t t = now_ns(); through((VkQueue)&s.queue, &info); samples[i] = (uint32_t)(now_ns() - t); }
    percentiles("through_layer", samples, N);

    // And the mean with no clock inside the loop.
    uint64_t t = now_ns();
    for (int i = 0; i < N; i++) direct((VkQueue)&s.queue, &info);
    uint64_t direct_total = now_ns() - t;
    t = now_ns();
    for (int i = 0; i < N; i++) through((VkQueue)&s.queue, &info);
    uint64_t through_total = now_ns() - t;
    printf("direct_mean_ns=%.1f\nthrough_layer_mean_ns=%.1f\n", (double)direct_total / N, (double)through_total / N);

    free(samples);
    destroy_device(layer, &s);
    destroy_instance(layer, &s);
}

static void section_cycles(const char *path, const Layer *layer)
{
    // HARNESS_CYCLES: how many, 1,000 unless given. Memory is compared between the end of the first tenth and the end.
    const int CYCLES = getenv("HARNESS_CYCLES") != NULL ? atoi(getenv("HARNESS_CYCLES")) : 1000, WARM = CYCLES / 10;
    VkPresentInfoKHR info = { .sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
    long resident_start = 0, virtual_start = 0;
    int threads_start = 0;
    long created = instances_created;
    uint64_t start = now_ns();
    for (int i = 0; i < CYCLES + WARM; i++)
    {
        if (i == WARM) { resident_start = resident_kb(); virtual_start = virtual_kb(); threads_start = thread_count(); }
        if (i > WARM && (i - WARM) % (CYCLES / 10) == 0) printf("cycles_resident_growth_kb_at_%d=%ld\n", i - WARM, resident_kb() - resident_start);

        // What the loader does for every instance: open the library, negotiate, build the chain, and close the
        // library again when the instance has gone.
        Layer again;
        Session s = { 0 };
        if (!open_layer(path, &again)) return;
        CHECK(again.get_instance_proc_addr == layer->get_instance_proc_addr, "the library moved between opens");
        if (!create_instance(&again, &s) || !create_device(&again, &s)) return;
        for (int p = 0; p < 20; p++) s.present((VkQueue)&s.queue, &info);
        CHECK(s.queue.device->presents == 20, "cycle %d: %ld presents", i, s.queue.device->presents);
        destroy_device(&again, &s);
        destroy_instance(&again, &s);
        dlclose(again.library);
    }
    printf("cycles=%d\ncycle_mean_us=%.1f\n", CYCLES, (double)(now_ns() - start) / (CYCLES + WARM) / 1000.0);
    printf("cycles_resident_growth_kb=%ld\ncycles_virtual_growth_kb=%ld\ncycles_thread_growth=%d\n", resident_kb() - resident_start, virtual_kb() - virtual_start, thread_count() - threads_start);
    CHECK(instances_created - created == CYCLES + WARM, "instances created %ld", instances_created - created);
    CHECK(instances_created == instances_destroyed && devices_created == devices_destroyed, "created and destroyed differ: %ld/%ld instances, %ld/%ld devices", instances_created, instances_destroyed, devices_created, devices_destroyed);
}

static void section_unload(const Layer *layer)
{
    // The loader closes the library when the last instance goes. A .NET library cannot be unloaded: it has to stay
    // mapped, with its threads, and work when opened again.
    Dl_info where;
    if (dladdr((void *)layer->get_instance_proc_addr, &where) == 0) { printf("FAIL dladdr\n"); failures++; return; }
    char path[4096];
    snprintf(path, sizeof path, "%s", where.dli_fname);
    for (int i = 0; i < 8; i++) dlclose(layer->library);   // more closes than opens
    usleep(500 * 1000);                                    // long enough for the runtime's thread to wake
    printf("mapped_after_dlclose=%d\n", is_mapped("libVkLayer_nvhdrvk.so"));
    CHECK(is_mapped("libVkLayer_nvhdrvk.so") == 1, "dlclose unmapped a library whose runtime and threads are still running");
    if (is_mapped("libVkLayer_nvhdrvk.so") != 1) return;
    Layer again;
    Session s = { 0 };
    if (!open_layer(path, &again)) return;
    printf("same_address_after_reopen=%d\n", again.get_instance_proc_addr == layer->get_instance_proc_addr);
    if (create_instance(&again, &s) && create_device(&again, &s))
    {
        VkPresentInfoKHR info = { .sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
        printf("works_after_reopen=%d\n", s.present((VkQueue)&s.queue, &info) == VK_SUBOPTIMAL_KHR);
        destroy_device(&again, &s);
        destroy_instance(&again, &s);
    }
}

typedef struct Worker { const Layer *layer; int presents; int ok; } Worker;

static void *worker_main(void *argument)
{
    Worker *w = argument;
    Session s = { 0 };
    VkPresentInfoKHR info = { .sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
    for (int round = 0; round < 20; round++)
    {
        if (!create_instance(w->layer, &s) || !create_device(w->layer, &s)) return NULL;
        for (int i = 0; i < w->presents / 20; i++) if (s.present((VkQueue)&s.queue, &info) != VK_SUBOPTIMAL_KHR) return NULL;
        if (s.queue.device->presents != w->presents / 20) return NULL;
        destroy_device(w->layer, &s);
        destroy_instance(w->layer, &s);
    }
    w->ok = 1;
    return NULL;
}

// A thread that never calls the layer, and spends its time in system calls and in a tight loop: what a game's
// other threads look like to the runtime when it collects.
static volatile int bystander_stop;
static volatile unsigned long bystander_progress;
static void *bystander_main(void *argument)
{
    (void)argument;
    while (!bystander_stop) { for (volatile int i = 0; i < 100000; i++) { } bystander_progress++; usleep(100); }
    return NULL;
}

static void section_threads(const Layer *layer)
{
    enum { THREADS = 8 };
    pthread_t threads[THREADS], bystander;
    Worker workers[THREADS];
    int threads_before = thread_count();
    pthread_create(&bystander, NULL, bystander_main, NULL);
    uint64_t start = now_ns();
    for (int i = 0; i < THREADS; i++) { workers[i] = (Worker){ .layer = layer, .presents = 200000 }; pthread_create(&threads[i], NULL, worker_main, &workers[i]); }
    int ok = 0;
    for (int i = 0; i < THREADS; i++) { pthread_join(threads[i], NULL); ok += workers[i].ok; }
    unsigned long progress = bystander_progress;
    bystander_stop = 1;
    pthread_join(bystander, NULL);
    printf("threads_ok=%d_of_%d\nthreads_ms=%llu\nbystander_ran=%d\n", ok, THREADS, (unsigned long long)(now_ns() - start) / 1000000, progress > 0);
    CHECK(ok == THREADS, "%d of %d threads finished", ok, THREADS);

    // Threads that used the layer and have exited: the runtime must let go of them. A joined thread can still be
    // listed for a moment (the join returns when the thread's id is cleared, before the kernel has removed the
    // task), so the count is given a second to settle.
    int left = thread_count() - threads_before;
    for (int i = 0; i < 1000 && left > 0; i++) { usleep(1000); left = thread_count() - threads_before; }
    printf("threads_after_join=%d\n", left);
}

static void section_fork(const Layer *layer)
{
    // A process that forks after the runtime has started. The child has only the thread that forked: the runtime's
    // other threads do not exist in it.
    Session s = { 0 };
    if (!create_instance(layer, &s) || !create_device(layer, &s)) return;
    VkPresentInfoKHR info = { .sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
    for (int i = 0; i < 100; i++) s.present((VkQueue)&s.queue, &info);
    fflush(stdout);

    for (int kind = 0; kind < 3; kind++)
    {
        pid_t child = fork();
        if (child == 0)
        {
            alarm(20);   // a child that hangs is killed, and reported by its signal
            if (kind == 0) _exit(0);                                    // fork and leave: what a launcher does before exec
            for (int i = 0; i < 5000; i++) if (s.present((VkQueue)&s.queue, &info) != VK_SUBOPTIMAL_KHR) _exit(3);
            if (kind == 2)
            {
                Session other = { 0 };
                if (!create_instance(layer, &other) || !create_device(layer, &other)) _exit(4);
                for (int i = 0; i < 5000; i++) other.present((VkQueue)&other.queue, &info);
                destroy_device(layer, &other);
                destroy_instance(layer, &other);
            }
            _exit(0);
        }
        int status = 0;
        waitpid(child, &status, 0);
        const char *what = kind == 0 ? "exit" : kind == 1 ? "present" : "create";
        printf("fork_child_%s_pid=%d\n", what, (int)child);
        if (WIFEXITED(status)) printf("fork_child_%s=exit_%d\n", what, WEXITSTATUS(status));
        else if (WIFSIGNALED(status)) printf("fork_child_%s=signal_%d\n", what, WTERMSIG(status));
    }

    for (int i = 0; i < 1000; i++) s.present((VkQueue)&s.queue, &info);
    printf("fork_parent_pid=%d\n", (int)getpid());
    printf("parent_works_after_fork=%d\n", s.queue.device->presents == 1100);
    destroy_device(layer, &s);
    destroy_instance(layer, &s);
}

static int wanted(int argc, char **argv, const char *section)
{
    if (argc <= 2) return 1;
    for (int i = 2; i < argc; i++) if (strcmp(argv[i], section) == 0) return 1;
    return 0;
}

int main(int argc, char **argv)
{
    if (argc < 2) { fprintf(stderr, "usage: harness <path to libVkLayer_nvhdrvk.so> [functions signals overhead cycles threads fork unload]\n"); return 2; }
    setvbuf(stdout, NULL, _IOLBF, 0);
    install_host_fault_handler();

    Layer layer;
    section_load(argv[1], &layer);
    if (layer.library == NULL || layer.get_instance_proc_addr == NULL) return 1;
    if (wanted(argc, argv, "functions")) section_functions(&layer);
    if (wanted(argc, argv, "signals")) section_signals(&layer);
    if (wanted(argc, argv, "overhead")) section_overhead(&layer);
    if (wanted(argc, argv, "cycles")) section_cycles(argv[1], &layer);
    if (wanted(argc, argv, "threads")) section_threads(&layer);
    if (wanted(argc, argv, "fork")) section_fork(&layer);
    if (wanted(argc, argv, "unload")) section_unload(&layer);
    CHECK(wrong_handle_lookups == 0, "the layer asked the chain %ld times with a handle of the wrong kind", wrong_handle_lookups);
    printf("wrong_handle_lookups=%ld\n", wrong_handle_lookups);
    printf("failures=%d\n", failures);
    return failures == 0 ? 0 : 1;
}
