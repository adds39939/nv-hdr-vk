/*
 * A stand-in for a Wayland compositor that has nothing but keyboards and pointers, for the tests of NvHdrVk.Input's Wayland
 * listener (tests/NvHdrVk.Input.Tests). Nothing is drawn and no real input is involved: the test tells it on
 * standard input what the "user" does, and it sends the events a compositor would.
 *
 *   wayland-keys <socket path>
 *
 * It listens on the socket it is given (a path of the test's own: never the session's XDG_RUNTIME_DIR), prints
 * "ready", and offers wl_compositor (enough for wl_compositor.create_surface) and seat 0, a wl_seat with a keyboard.
 * Then it obeys one command per line, and answers each with "ok <the command>" once the events it caused have been
 * written to the clients' sockets, so a test never has to guess how long to wait:
 *
 *   enter <seat> [code...]     the client's surface gets that seat's keyboard focus, with these keys held
 *   leave <seat>               and loses it
 *   key <seat> <code> <0|1>    a key (a Linux evdev code) goes up or down
 *   burst <seat> <code> <n>    n presses and releases of a key, as fast as the clients read them
 *   modifiers <seat> <mask>    wl_keyboard.modifiers, which the listener must ignore
 *   keymap <seat>              sends the keymap again, as on a layout change
 *   caps <seat> <0|1>          the seat loses or regains its keyboard capability
 *   remove <seat>              the seat's global is removed
 *   add <seat> [version]       and added (again): seat 1 is a second seat; the version is what it is advertised at
 *   count <seat>               answers "ok count <seat> seats=<n> keyboards=<n>": the objects clients have on it
 *   pcaps <seat> <mask>        the seat's capabilities become this (1 a pointer, 2 a keyboard)
 *   pointer-enter <seat> <x> <y> [n]   the pointer comes over the client's surface (its nth, from 0), at this place in it
 *   pointer-leave <seat>       and leaves it
 *   motion <seat> <x> <y>      it moves
 *   button <seat> <code> <0|1> a button (a Linux evdev code) goes up or down
 *   axis <seat> <value> <120ths>   the wheel turns: wl_pointer.axis with the value, and, where the client's
 *                              version has one, the same turn in notches (axis_value120, or axis_discrete)
 *   await-pointers <seat> <n>  answers once the clients have exactly that many wl_pointer objects on the seat
 *   await-surfaces <seat> <n>  answers once the clients have exactly that many surfaces (the seat is not looked at)
 *   await <seat> <seats> <keyboards>   answers once the clients have exactly that many objects on the seat
 *   colour <seat> on|off       offers wp_color_manager_v1 (version 1), or takes it away; not offered at the start
 *                              (the seat is not looked at, here and below)
 *   luminance <seat> <max> <reference> <target max>
 *                              what is preferred for every surface from now on: the colour volume's most and
 *                              its reference white, and the target's most (0: no target is stated), in nits;
 *                              every surface's feedback is told that the preference changed
 *   describe <seat> ready|failed|icc|silent
 *                              how a description that is asked for answers from now on: ready (the start),
 *                              failed, ready and with an ICC file among its information, or not at all
 *   await-colour <seat> <feedbacks> <descriptions>
 *                              answers once the clients have exactly that many surface feedbacks and image
 *                              descriptions
 *   relative <seat> <dx> <dy>  the mouse moves by so much: zwp_relative_pointer_v1.relative_motion, to whoever has
 *                              the pointer
 *   shell <seat> on|off        offers zwlr_layer_shell_v1 (version 4), or takes it away; offered at the start
 *   await-overlay <seat> <0|1> answers once a layer surface that takes input is mapped, or once none is
 *   overlay <seat>             answers "ok overlay <seat> mapped=<0|1> keys=<0|1> locked=<0|1> hidden=<0|1> width=<n>
 *                              height=<n> layer=<n> anchor=<n> zone=<n> layers=<n>": the mapped layer surface's
 *                              state (its pointer lock active, the cursor hidden over it, its size as its viewport
 *                              states it), and how many layer surfaces clients have
 *   close-overlay <seat>       every layer surface is told it is closed
 *   quit                       exits
 *
 * A layer surface (zwlr_layer_shell_v1, with wp_viewporter, zwp_pointer_constraints_v1, zwp_relative_pointer_manager_v1
 * and wl_shm beside it) is configured at its first commit, at the size it asked for or else 1920x1080, and mapped at
 * the first commit with a buffer after its configure was acknowledged. While a mapped one has the keyboard to itself
 * (keyboard_interactivity exclusive), its client has the keyboard and the pointer, and no other client does: the
 * others are sent leave, and enter again when it is unmapped. One that takes no keyboard (keyboard_interactivity
 * none) has the pointer alone, being over everything: the other clients keep the keyboard, and its pointer lock is
 * never active, as KWin locks a pointer for the active window only ("overlay" says keys=0 and locked=0 for it). A
 * client that has a layer surface is otherwise sent neither. The seat is not looked at by the commands about layer
 * surfaces.
 *
 * It also exits when standard input ends, so it cannot outlive the test that started it.
 */
#define _GNU_SOURCE
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>

#include <linux/sockios.h>
#include <wayland-server.h>

/* Made by wayland-scanner from the files in protocol/ (build.sh). */
#include "color-management-v1-server.h"
#include "pointer-constraints-unstable-v1-server.h"
#include "relative-pointer-unstable-v1-server.h"
#include "viewporter-server.h"
#include "wlr-layer-shell-unstable-v1-server.h"

#define SEATS 2
#define KEYS 768
#define OUTPUT_WIDTH 1920
#define OUTPUT_HEIGHT 1080

/* zwlr_layer_surface_v1.keyboard_interactivity: the surface has the keyboard to itself (version 1 says "true"). */
#define KEYBOARD_EXCLUSIVE 1

struct layer;

/* What a wl_surface has: whether a buffer is attached (pending and committed), its viewport's size, its role. */
struct surface_state {
    struct wl_resource *resource;
    int pending_attached;
    int pending_buffer;
    int buffer;
    int32_t view_width, view_height;
    struct layer *layer;
};

/* A zwlr_layer_surface_v1. */
struct layer {
    struct wl_resource *resource;
    struct surface_state *surface; /* null once the surface is gone */
    uint32_t width, height, anchor, layer_value, interactivity, serial;
    int32_t zone;
    int configured, acked, mapped;
    struct wl_list link;
};

struct seat {
    int index;
    struct wl_global *global;
    uint32_t capabilities;
    int focused;
    uint8_t down[KEYS];
    struct wl_list resources; /* the wl_seat objects clients have bound */
    struct wl_list keyboards; /* their wl_keyboard objects */
    struct wl_list pointers;  /* their wl_pointer objects */
    int pointer_inside;
    int pointer_surface; /* which of the client's surfaces it is over */
    double pointer_x, pointer_y;
};

static struct wl_display *display;
static struct seat seats[SEATS];
static struct wl_list surfaces;

/* Layer surfaces, and the mapped one that has the keyboard to itself. */
static struct wl_global *shell_global;
static struct wl_list layers;
static struct layer *overlay;
static struct wl_list viewports;   /* wp_viewport, their data the surface_state */
static struct wl_list locks;       /* zwp_locked_pointer_v1, their data the surface_state */
static struct wl_list relatives;   /* zwp_relative_pointer_v1 */
static int cursor_hidden;          /* the overlay's client last set no cursor */
static int running = 1;
static uint32_t clock_ms = 1000;

/* An "await" that has not been answered yet. */
static struct {
    int active;
    int seat;
    int seat_count;
    int keyboard_count;
    char line[256];
} awaited;

/* An "await-pointers" that has not been answered yet. */
static struct {
    int active;
    int seat;
    int pointer_count;
    char line[256];
} awaited_pointers;

/* The colour manager: what is preferred for every surface, and how a description answers. */
enum { DESCRIBE_READY, DESCRIBE_FAILED, DESCRIBE_ICC, DESCRIBE_SILENT };
static struct wl_global *colour_global;
static struct wl_list colour_managers;
static struct wl_list feedbacks;
static struct wl_list descriptions;
static uint32_t luminance_max = 600, luminance_reference = 203, luminance_target_max = 600;
static uint32_t identity = 1;
static int describe = DESCRIBE_READY;

/* An "await-colour" that has not been answered yet. */
static struct {
    int active;
    int feedback_count;
    int description_count;
    char line[256];
} awaited_colour;

/* An "await-overlay" that has not been answered yet. */
static struct {
    int active;
    int mapped;
    char line[256];
} awaited_overlay;

/* An "await-surfaces" that has not been answered yet. */
static struct {
    int active;
    int surface_count;
    char line[256];
} awaited_surfaces;

static void unlink_resource(struct wl_resource *resource)
{
    wl_list_remove(wl_resource_get_link(resource));
}

static void destroy_request(struct wl_client *client, struct wl_resource *resource)
{
    (void)client;
    wl_resource_destroy(resource);
}

static void map_overlay(struct layer *layer);
static void unmap_overlay(struct layer *layer);

/* Whether the mapped overlay has the keyboard too: one that asked for none has the pointer alone. */
static int overlay_keys(void)
{
    return overlay != NULL && overlay->interactivity == KEYBOARD_EXCLUSIVE;
}

/* Whether this client is one the seat's input goes to while no overlay has it: every client but one that has a layer
 * surface. */
static int ordinary(struct wl_client *client)
{
    struct layer *layer;
    wl_list_for_each(layer, &layers, link) {
        if (wl_resource_get_client(layer->resource) == client) {
            return 0;
        }
    }

    return 1;
}

/* Whether the seat's pointer goes to this pointer's client: the overlay's alone while one is mapped, and otherwise
 * every client's but one that has a layer surface. */
static int receives(struct wl_resource *input)
{
    struct wl_client *client = wl_resource_get_client(input);
    if (overlay != NULL) {
        return client == wl_resource_get_client(overlay->resource);
    }

    return ordinary(client);
}

/* The same for a keyboard: the overlay's client alone only while the overlay has the keyboard to itself. */
static int receives_keys(struct wl_resource *keyboard)
{
    struct wl_client *client = wl_resource_get_client(keyboard);
    if (overlay_keys()) {
        return client == wl_resource_get_client(overlay->resource);
    }

    return ordinary(client);
}

static void surface_attach(struct wl_client *client, struct wl_resource *resource, struct wl_resource *buffer, int32_t x, int32_t y)
{
    struct surface_state *surface = wl_resource_get_user_data(resource);
    (void)client;
    (void)x;
    (void)y;
    surface->pending_attached = 1;
    surface->pending_buffer = buffer != NULL;
}

static void surface_damage(struct wl_client *client, struct wl_resource *resource, int32_t x, int32_t y, int32_t width, int32_t height)
{
    (void)client;
    (void)resource;
    (void)x;
    (void)y;
    (void)width;
    (void)height;
}

static void surface_frame(struct wl_client *client, struct wl_resource *resource, uint32_t id)
{
    struct wl_resource *callback = wl_resource_create(client, &wl_callback_interface, 1, id);
    (void)resource;
    if (callback != NULL) {
        wl_callback_send_done(callback, clock_ms);
        wl_resource_destroy(callback);
    }
}

static void surface_region(struct wl_client *client, struct wl_resource *resource, struct wl_resource *region)
{
    (void)client;
    (void)resource;
    (void)region;
}

/* A layer surface is configured at its first commit and mapped at the first with a buffer after the configure was
 * acknowledged; a commit without a buffer unmaps it. */
static void surface_commit(struct wl_client *client, struct wl_resource *resource)
{
    struct surface_state *surface = wl_resource_get_user_data(resource);
    struct layer *layer = surface->layer;
    (void)client;
    if (surface->pending_attached) {
        surface->buffer = surface->pending_buffer;
        surface->pending_attached = 0;
    }

    if (layer == NULL) {
        return;
    }

    if (!layer->configured) {
        layer->configured = 1;
        layer->serial = wl_display_next_serial(display);
        zwlr_layer_surface_v1_send_configure(layer->resource, layer->serial,
            layer->width != 0 ? layer->width : OUTPUT_WIDTH, layer->height != 0 ? layer->height : OUTPUT_HEIGHT);
    } else if (surface->buffer && layer->acked && !layer->mapped) {
        map_overlay(layer);
    } else if (!surface->buffer && layer->mapped) {
        unmap_overlay(layer);
    }
}

static void surface_number(struct wl_client *client, struct wl_resource *resource, int32_t number)
{
    (void)client;
    (void)resource;
    (void)number;
}

static void surface_offset(struct wl_client *client, struct wl_resource *resource, int32_t x, int32_t y)
{
    (void)client;
    (void)resource;
    (void)x;
    (void)y;
}

/* wl_surface: what the keyboard enters, and a layer surface's. */
static const struct wl_surface_interface surface_implementation = {
    .destroy = destroy_request,
    .attach = surface_attach,
    .damage = surface_damage,
    .frame = surface_frame,
    .set_opaque_region = surface_region,
    .set_input_region = surface_region,
    .commit = surface_commit,
    .set_buffer_transform = surface_number,
    .set_buffer_scale = surface_number,
    .damage_buffer = surface_damage,
    .offset = surface_offset,
};

static void forget_surface(struct wl_resource *resource)
{
    struct surface_state *surface = wl_resource_get_user_data(resource);
    struct wl_resource *other;
    if (surface->layer != NULL) {
        if (surface->layer->mapped) {
            unmap_overlay(surface->layer);
        }
        surface->layer->surface = NULL;
    }

    wl_resource_for_each(other, &viewports) {
        if (wl_resource_get_user_data(other) == surface) {
            wl_resource_set_user_data(other, NULL);
        }
    }

    wl_resource_for_each(other, &locks) {
        if (wl_resource_get_user_data(other) == surface) {
            wl_resource_set_user_data(other, NULL);
        }
    }

    unlink_resource(resource);
    free(surface);
}

static void create_surface(struct wl_client *client, struct wl_resource *compositor, uint32_t id)
{
    struct surface_state *state = calloc(1, sizeof *state);
    struct wl_resource *surface = state == NULL ? NULL : wl_resource_create(client, &wl_surface_interface, wl_resource_get_version(compositor), id);
    if (surface == NULL) {
        free(state);
        wl_client_post_no_memory(client);
        return;
    }

    state->resource = surface;
    wl_resource_set_implementation(surface, &surface_implementation, state, forget_surface);
    wl_list_insert(surfaces.prev, wl_resource_get_link(surface));
}

static const struct wl_compositor_interface compositor_implementation = {
    .create_surface = create_surface,
};

static void bind_compositor(struct wl_client *client, void *data, uint32_t version, uint32_t id)
{
    struct wl_resource *resource = wl_resource_create(client, &wl_compositor_interface, (int)version, id);
    (void)data;
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }

    wl_resource_set_implementation(resource, &compositor_implementation, NULL, NULL);
}

/* The client's nth surface, in the order it made them. */
static struct wl_resource *nth_surface_of(struct wl_client *client, int n)
{
    struct wl_resource *surface;
    wl_resource_for_each(surface, &surfaces) {
        if (wl_resource_get_client(surface) == client && n-- == 0) {
            return surface;
        }
    }

    return NULL;
}

static struct wl_resource *surface_of(struct wl_client *client)
{
    return nth_surface_of(client, 0);
}

/* A keymap as a real compositor sends one: a descriptor the client must close. The text is not a usable keymap. */
static void send_keymap(struct wl_resource *keyboard)
{
    static const char text[] = "xkb_keymap { };";
    int fd = memfd_create("wayland-keys-keymap", MFD_CLOEXEC);
    if (fd < 0 || write(fd, text, sizeof text) != (ssize_t)sizeof text) {
        perror("wayland-keys: keymap");
        exit(1);
    }

    wl_keyboard_send_keymap(keyboard, WL_KEYBOARD_KEYMAP_FORMAT_XKB_V1, fd, sizeof text);
    close(fd);
}

static void send_enter(struct seat *seat, struct wl_resource *keyboard)
{
    struct wl_resource *surface = overlay_keys() && overlay->surface != NULL && wl_resource_get_client(keyboard) == wl_resource_get_client(overlay->resource)
        ? overlay->surface->resource : surface_of(wl_resource_get_client(keyboard));
    struct wl_array keys;
    if (surface == NULL) {
        return;
    }

    wl_array_init(&keys);
    for (uint32_t code = 0; code < KEYS; code++) {
        if (seat->down[code]) {
            uint32_t *slot = wl_array_add(&keys, sizeof *slot);
            if (slot != NULL) {
                *slot = code;
            }
        }
    }

    wl_keyboard_send_enter(keyboard, wl_display_next_serial(display), surface, &keys);
    wl_array_release(&keys);
}

static const struct wl_keyboard_interface keyboard_implementation = {
    .release = destroy_request,
};

static void seat_get_keyboard(struct wl_client *client, struct wl_resource *seat_resource, uint32_t id)
{
    struct seat *seat = wl_resource_get_user_data(seat_resource);
    struct wl_resource *keyboard = wl_resource_create(client, &wl_keyboard_interface, wl_resource_get_version(seat_resource), id);
    if (keyboard == NULL) {
        wl_client_post_no_memory(client);
        return;
    }

    wl_resource_set_implementation(keyboard, &keyboard_implementation, seat, unlink_resource);
    wl_list_insert(seat->keyboards.prev, wl_resource_get_link(keyboard));
    send_keymap(keyboard);
    if (wl_resource_get_version(keyboard) >= WL_KEYBOARD_REPEAT_INFO_SINCE_VERSION) {
        wl_keyboard_send_repeat_info(keyboard, 25, 600);
    }

    /* A keyboard made while the client already has the focus is told so, as compositors do. */
    if ((seat->focused || overlay_keys()) && receives_keys(keyboard)) {
        send_enter(seat, keyboard);
    }
}

static void pointer_frame(struct wl_resource *pointer)
{
    if (wl_resource_get_version(pointer) >= WL_POINTER_FRAME_SINCE_VERSION) {
        wl_pointer_send_frame(pointer);
    }
}

static void send_pointer_enter(struct seat *seat, struct wl_resource *pointer)
{
    struct wl_resource *surface;
    if (overlay != NULL && wl_resource_get_client(pointer) == wl_resource_get_client(overlay->resource)) {
        /* The overlay covers the output: the pointer is in its middle as far as anybody can say. */
        if (overlay->surface != NULL) {
            wl_pointer_send_enter(pointer, wl_display_next_serial(display), overlay->surface->resource,
                                  wl_fixed_from_int(OUTPUT_WIDTH / 2), wl_fixed_from_int(OUTPUT_HEIGHT / 2));
            pointer_frame(pointer);
        }
        return;
    }

    surface = nth_surface_of(wl_resource_get_client(pointer), seat->pointer_surface);
    if (surface == NULL) {
        return;
    }
    wl_pointer_send_enter(pointer, wl_display_next_serial(display), surface,
                          wl_fixed_from_double(seat->pointer_x), wl_fixed_from_double(seat->pointer_y));
    pointer_frame(pointer);
}

static void pointer_set_cursor(struct wl_client *client, struct wl_resource *resource, uint32_t serial,
                               struct wl_resource *surface, int32_t x, int32_t y)
{
    (void)resource;
    (void)serial;
    (void)x;
    (void)y;
    if (overlay != NULL && client == wl_resource_get_client(overlay->resource)) {
        cursor_hidden = surface == NULL;
    }
}

static const struct wl_pointer_interface pointer_implementation = {
    .set_cursor = pointer_set_cursor,
    .release = destroy_request,
};

static void seat_get_pointer(struct wl_client *client, struct wl_resource *seat_resource, uint32_t id)
{
    struct seat *seat = wl_resource_get_user_data(seat_resource);
    struct wl_resource *pointer = wl_resource_create(client, &wl_pointer_interface, wl_resource_get_version(seat_resource), id);
    if (pointer == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(pointer, &pointer_implementation, seat, unlink_resource);
    wl_list_insert(seat->pointers.prev, wl_resource_get_link(pointer));

    /* A pointer made while it is already over the client's surface is told so, as compositors do. */
    if ((seat->pointer_inside || overlay != NULL) && receives(pointer)) {
        send_pointer_enter(seat, pointer);
    }
}

/* Touch is never asked for by the tests; the object is made so that the id is known. */

static void seat_get_touch(struct wl_client *client, struct wl_resource *seat_resource, uint32_t id)
{
    wl_resource_create(client, &wl_touch_interface, wl_resource_get_version(seat_resource), id);
}

static const struct wl_seat_interface seat_implementation = {
    .get_pointer = seat_get_pointer,
    .get_keyboard = seat_get_keyboard,
    .get_touch = seat_get_touch,
    .release = destroy_request,
};

static void bind_seat(struct wl_client *client, void *data, uint32_t version, uint32_t id)
{
    struct seat *seat = data;
    struct wl_resource *resource = wl_resource_create(client, &wl_seat_interface, (int)version, id);
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }

    wl_resource_set_implementation(resource, &seat_implementation, seat, unlink_resource);
    wl_list_insert(seat->resources.prev, wl_resource_get_link(resource));
    wl_seat_send_capabilities(resource, seat->capabilities);
    if (version >= WL_SEAT_NAME_SINCE_VERSION) {
        wl_seat_send_name(resource, seat->index == 0 ? "seat0" : "seat1");
    }
}

/* The overlay is mapped: the seats' keyboards and pointers leave the other clients and enter it. */
static void map_overlay(struct layer *layer)
{
    uint32_t serial = wl_display_next_serial(display);
    struct wl_resource *resource;
    int keys = layer->interactivity == KEYBOARD_EXCLUSIVE;
    layer->mapped = 1;
    if (overlay != NULL) {
        return;
    }

    for (int i = 0; i < SEATS; i++) {
        struct seat *seat = &seats[i];
        wl_resource_for_each(resource, &seat->keyboards) {
            struct wl_resource *surface = surface_of(wl_resource_get_client(resource));
            if (keys && seat->focused && receives_keys(resource) && surface != NULL) {
                wl_keyboard_send_leave(resource, serial, surface);
            }
        }
        wl_resource_for_each(resource, &seat->pointers) {
            struct wl_resource *surface = nth_surface_of(wl_resource_get_client(resource), seat->pointer_surface);
            if (seat->pointer_inside && receives(resource) && surface != NULL) {
                wl_pointer_send_leave(resource, serial, surface);
                pointer_frame(resource);
            }
        }
    }

    overlay = layer;
    cursor_hidden = 0;
    for (int i = 0; i < SEATS; i++) {
        struct seat *seat = &seats[i];
        wl_resource_for_each(resource, &seat->keyboards) {
            if (keys && receives_keys(resource)) {
                send_enter(seat, resource);
            }
        }
        wl_resource_for_each(resource, &seat->pointers) {
            if (receives(resource) && (seat->capabilities & WL_SEAT_CAPABILITY_POINTER)) {
                send_pointer_enter(seat, resource);
            }
        }
    }

    wl_resource_for_each(resource, &locks) {
        if (keys && wl_resource_get_user_data(resource) == layer->surface) {
            zwp_locked_pointer_v1_send_locked(resource);
        }
    }
}

/* The overlay is unmapped: its client loses the keyboard and the pointer, and the others have them again. */
static void unmap_overlay(struct layer *layer)
{
    uint32_t serial = wl_display_next_serial(display);
    struct wl_resource *resource;
    int keys = layer->interactivity == KEYBOARD_EXCLUSIVE;
    layer->mapped = 0;
    if (overlay != layer) {
        return;
    }

    for (int i = 0; i < SEATS; i++) {
        struct seat *seat = &seats[i];
        wl_resource_for_each(resource, &seat->keyboards) {
            if (keys && receives_keys(resource) && layer->surface != NULL) {
                wl_keyboard_send_leave(resource, serial, layer->surface->resource);
            }
        }
        wl_resource_for_each(resource, &seat->pointers) {
            if (receives(resource) && layer->surface != NULL) {
                wl_pointer_send_leave(resource, serial, layer->surface->resource);
                pointer_frame(resource);
            }
        }
    }

    wl_resource_for_each(resource, &locks) {
        if (keys && layer->surface != NULL && wl_resource_get_user_data(resource) == layer->surface) {
            zwp_locked_pointer_v1_send_unlocked(resource);
        }
    }

    overlay = NULL;
    cursor_hidden = 0;
    for (int i = 0; i < SEATS; i++) {
        struct seat *seat = &seats[i];
        wl_resource_for_each(resource, &seat->keyboards) {
            if (keys && seat->focused && receives_keys(resource)) {
                send_enter(seat, resource);
            }
        }
        wl_resource_for_each(resource, &seat->pointers) {
            if (seat->pointer_inside && receives(resource)) {
                send_pointer_enter(seat, resource);
            }
        }
    }
}

/* zwlr_layer_surface_v1. */
static void layer_set_size(struct wl_client *client, struct wl_resource *resource, uint32_t width, uint32_t height)
{
    struct layer *layer = wl_resource_get_user_data(resource);
    (void)client;
    layer->width = width;
    layer->height = height;
}

static void layer_set_anchor(struct wl_client *client, struct wl_resource *resource, uint32_t anchor)
{
    struct layer *layer = wl_resource_get_user_data(resource);
    (void)client;
    layer->anchor = anchor;
}

static void layer_set_exclusive_zone(struct wl_client *client, struct wl_resource *resource, int32_t zone)
{
    struct layer *layer = wl_resource_get_user_data(resource);
    (void)client;
    layer->zone = zone;
}

static void layer_set_margin(struct wl_client *client, struct wl_resource *resource, int32_t top, int32_t right, int32_t bottom, int32_t left)
{
    (void)client;
    (void)resource;
    (void)top;
    (void)right;
    (void)bottom;
    (void)left;
}

static void layer_set_keyboard_interactivity(struct wl_client *client, struct wl_resource *resource, uint32_t interactivity)
{
    struct layer *layer = wl_resource_get_user_data(resource);
    (void)client;
    layer->interactivity = interactivity;
}

static void layer_get_popup(struct wl_client *client, struct wl_resource *resource, struct wl_resource *popup)
{
    (void)client;
    (void)resource;
    (void)popup;
}

static void layer_ack_configure(struct wl_client *client, struct wl_resource *resource, uint32_t serial)
{
    struct layer *layer = wl_resource_get_user_data(resource);
    (void)client;
    if (layer->configured && serial == layer->serial) {
        layer->acked = 1;
    }
}

static void layer_set_layer(struct wl_client *client, struct wl_resource *resource, uint32_t value)
{
    struct layer *layer = wl_resource_get_user_data(resource);
    (void)client;
    layer->layer_value = value;
}

static void layer_set_exclusive_edge(struct wl_client *client, struct wl_resource *resource, uint32_t edge)
{
    (void)client;
    (void)resource;
    (void)edge;
}

static const struct zwlr_layer_surface_v1_interface layer_implementation = {
    .set_size = layer_set_size,
    .set_anchor = layer_set_anchor,
    .set_exclusive_zone = layer_set_exclusive_zone,
    .set_margin = layer_set_margin,
    .set_keyboard_interactivity = layer_set_keyboard_interactivity,
    .get_popup = layer_get_popup,
    .ack_configure = layer_ack_configure,
    .destroy = destroy_request,
    .set_layer = layer_set_layer,
    .set_exclusive_edge = layer_set_exclusive_edge,
};

static void forget_layer(struct wl_resource *resource)
{
    struct layer *layer = wl_resource_get_user_data(resource);
    if (layer->mapped) {
        unmap_overlay(layer);
    }
    if (layer->surface != NULL) {
        layer->surface->layer = NULL;
    }
    wl_list_remove(&layer->link);
    free(layer);
}

static void shell_get_layer_surface(struct wl_client *client, struct wl_resource *shell, uint32_t id,
                                    struct wl_resource *surface, struct wl_resource *output, uint32_t value, const char *name)
{
    struct surface_state *state = wl_resource_get_user_data(surface);
    struct layer *layer = calloc(1, sizeof *layer);
    struct wl_resource *resource = layer == NULL ? NULL : wl_resource_create(client, &zwlr_layer_surface_v1_interface, wl_resource_get_version(shell), id);
    (void)output;
    (void)name;
    if (resource == NULL) {
        free(layer);
        wl_client_post_no_memory(client);
        return;
    }

    layer->resource = resource;
    layer->surface = state;
    layer->layer_value = value;
    state->layer = layer;
    wl_resource_set_implementation(resource, &layer_implementation, layer, forget_layer);
    wl_list_insert(layers.prev, &layer->link);
}

static const struct zwlr_layer_shell_v1_interface shell_implementation = {
    .get_layer_surface = shell_get_layer_surface,
    .destroy = destroy_request,
};

static void bind_shell(struct wl_client *client, void *data, uint32_t version, uint32_t id)
{
    struct wl_resource *resource = wl_resource_create(client, &zwlr_layer_shell_v1_interface, (int)version, id);
    (void)data;
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(resource, &shell_implementation, NULL, NULL);
}

/* wp_viewporter: a viewport's destination is the surface's size. */
static void viewport_set_source(struct wl_client *client, struct wl_resource *resource, wl_fixed_t x, wl_fixed_t y, wl_fixed_t width, wl_fixed_t height)
{
    (void)client;
    (void)resource;
    (void)x;
    (void)y;
    (void)width;
    (void)height;
}

static void viewport_set_destination(struct wl_client *client, struct wl_resource *resource, int32_t width, int32_t height)
{
    struct surface_state *surface = wl_resource_get_user_data(resource);
    (void)client;
    if (surface != NULL) {
        surface->view_width = width;
        surface->view_height = height;
    }
}

static const struct wp_viewport_interface viewport_implementation = {
    .destroy = destroy_request,
    .set_source = viewport_set_source,
    .set_destination = viewport_set_destination,
};

static void viewporter_get_viewport(struct wl_client *client, struct wl_resource *viewporter, uint32_t id, struct wl_resource *surface)
{
    struct wl_resource *resource = wl_resource_create(client, &wp_viewport_interface, wl_resource_get_version(viewporter), id);
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(resource, &viewport_implementation, wl_resource_get_user_data(surface), unlink_resource);
    wl_list_insert(viewports.prev, wl_resource_get_link(resource));
}

static const struct wp_viewporter_interface viewporter_implementation = {
    .destroy = destroy_request,
    .get_viewport = viewporter_get_viewport,
};

static void bind_viewporter(struct wl_client *client, void *data, uint32_t version, uint32_t id)
{
    struct wl_resource *resource = wl_resource_create(client, &wp_viewporter_interface, (int)version, id);
    (void)data;
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(resource, &viewporter_implementation, NULL, NULL);
}

/* zwp_pointer_constraints_v1: a lock is active while its surface is the mapped overlay and has the keyboard. */
static void locked_set_cursor_position_hint(struct wl_client *client, struct wl_resource *resource, wl_fixed_t x, wl_fixed_t y)
{
    (void)client;
    (void)resource;
    (void)x;
    (void)y;
}

static void constraint_set_region(struct wl_client *client, struct wl_resource *resource, struct wl_resource *region)
{
    (void)client;
    (void)resource;
    (void)region;
}

static const struct zwp_locked_pointer_v1_interface locked_implementation = {
    .destroy = destroy_request,
    .set_cursor_position_hint = locked_set_cursor_position_hint,
    .set_region = constraint_set_region,
};

static const struct zwp_confined_pointer_v1_interface confined_implementation = {
    .destroy = destroy_request,
    .set_region = constraint_set_region,
};

static void constraints_lock_pointer(struct wl_client *client, struct wl_resource *constraints, uint32_t id, struct wl_resource *surface,
                                     struct wl_resource *pointer, struct wl_resource *region, uint32_t lifetime)
{
    struct surface_state *state = wl_resource_get_user_data(surface);
    struct wl_resource *resource;
    (void)pointer;
    (void)region;
    (void)lifetime;

    /* A surface has one lock at a time: a second, while the first has not been destroyed, is the protocol's error. */
    wl_resource_for_each(resource, &locks) {
        if (wl_resource_get_user_data(resource) == state) {
            wl_resource_post_error(constraints, ZWP_POINTER_CONSTRAINTS_V1_ERROR_ALREADY_CONSTRAINED, "the surface is already locked");
            return;
        }
    }

    resource = wl_resource_create(client, &zwp_locked_pointer_v1_interface, wl_resource_get_version(constraints), id);
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(resource, &locked_implementation, state, unlink_resource);
    wl_list_insert(locks.prev, wl_resource_get_link(resource));
    if (overlay_keys() && overlay->surface == state) {
        zwp_locked_pointer_v1_send_locked(resource);
    }
}

static void constraints_confine_pointer(struct wl_client *client, struct wl_resource *constraints, uint32_t id, struct wl_resource *surface,
                                        struct wl_resource *pointer, struct wl_resource *region, uint32_t lifetime)
{
    struct wl_resource *resource = wl_resource_create(client, &zwp_confined_pointer_v1_interface, wl_resource_get_version(constraints), id);
    (void)surface;
    (void)pointer;
    (void)region;
    (void)lifetime;
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(resource, &confined_implementation, NULL, NULL);
}

static const struct zwp_pointer_constraints_v1_interface constraints_implementation = {
    .destroy = destroy_request,
    .lock_pointer = constraints_lock_pointer,
    .confine_pointer = constraints_confine_pointer,
};

static void bind_constraints(struct wl_client *client, void *data, uint32_t version, uint32_t id)
{
    struct wl_resource *resource = wl_resource_create(client, &zwp_pointer_constraints_v1_interface, (int)version, id);
    (void)data;
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(resource, &constraints_implementation, NULL, NULL);
}

/* zwp_relative_pointer_manager_v1. */
static const struct zwp_relative_pointer_v1_interface relative_implementation = {
    .destroy = destroy_request,
};

static void relative_get_relative_pointer(struct wl_client *client, struct wl_resource *manager, uint32_t id, struct wl_resource *pointer)
{
    struct wl_resource *resource = wl_resource_create(client, &zwp_relative_pointer_v1_interface, wl_resource_get_version(manager), id);
    (void)pointer;
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(resource, &relative_implementation, NULL, unlink_resource);
    wl_list_insert(relatives.prev, wl_resource_get_link(resource));
}

static const struct zwp_relative_pointer_manager_v1_interface relative_manager_implementation = {
    .destroy = destroy_request,
    .get_relative_pointer = relative_get_relative_pointer,
};

static void bind_relative(struct wl_client *client, void *data, uint32_t version, uint32_t id)
{
    struct wl_resource *resource = wl_resource_create(client, &zwp_relative_pointer_manager_v1_interface, (int)version, id);
    (void)data;
    if (resource == NULL) {
        wl_client_post_no_memory(client);
        return;
    }
    wl_resource_set_implementation(resource, &relative_manager_implementation, NULL, NULL);
}

static void send_key(struct seat *seat, uint32_t code, uint32_t state)
{
    struct wl_resource *keyboard;
    uint32_t serial = wl_display_next_serial(display);
    if (code < KEYS) {
        seat->down[code] = state != 0;
    }

    clock_ms++;
    wl_resource_for_each(keyboard, &seat->keyboards) {
        if (receives_keys(keyboard)) {
            wl_keyboard_send_key(keyboard, serial, clock_ms, code, state);
        }
    }
}

/*
 * Waits until the clients have read most of what was written to them. libwayland-server keeps 4 KiB for a client
 * whose socket is full and disconnects it when that overflows, which a burst written without a pause does in a few
 * milliseconds: a real keyboard cannot outrun a client, so this one does not either.
 */
static void wait_for_readers(void)
{
    struct wl_list *clients = wl_display_get_client_list(display);
    struct wl_client *client;
    wl_client_for_each(client, clients) {
        int unread = 0;
        while (ioctl(wl_client_get_fd(client), SIOCOUTQ, &unread) == 0 && unread > 32 * 1024) {
            usleep(50);
        }
    }
}

static int count(struct wl_list *list)
{
    return wl_list_length(list);
}

static void acknowledge(const char *line)
{
    wl_display_flush_clients(display);
    printf("ok %s\n", line);
    fflush(stdout);
}

static void answer_awaited(void)
{
    struct seat *seat = &seats[awaited.seat];
    if (awaited.active && count(&seat->resources) == awaited.seat_count && count(&seat->keyboards) == awaited.keyboard_count) {
        awaited.active = 0;
        acknowledge(awaited.line);
    }
}

static void answer_awaited_surfaces(void)
{
    if (awaited_surfaces.active && count(&surfaces) == awaited_surfaces.surface_count) {
        awaited_surfaces.active = 0;
        acknowledge(awaited_surfaces.line);
    }
}

static void answer_awaited_pointers(void)
{
    if (awaited_pointers.active && count(&seats[awaited_pointers.seat].pointers) == awaited_pointers.pointer_count) {
        awaited_pointers.active = 0;
        acknowledge(awaited_pointers.line);
    }
}

static void answer_awaited_overlay(void)
{
    if (awaited_overlay.active && (overlay != NULL) == awaited_overlay.mapped) {
        awaited_overlay.active = 0;
        acknowledge(awaited_overlay.line);
    }
}

static void answer_awaited_colour(void)
{
    if (awaited_colour.active && count(&feedbacks) == awaited_colour.feedback_count
        && count(&descriptions) == awaited_colour.description_count) {
        awaited_colour.active = 0;
        acknowledge(awaited_colour.line);
    }
}

/* wp_image_description_v1.get_information: everything is said at once, and the object goes with its last word. */
static void description_get_information(struct wl_client *client, struct wl_resource *description, uint32_t id)
{
    struct wl_resource *information = wl_resource_create(client, &wp_image_description_info_v1_interface,
        wl_resource_get_version(description), id);

    if (information == NULL) {
        wl_client_post_no_memory(client);
        return;
    }

    if (describe == DESCRIBE_ICC) {
        int file = memfd_create("icc", MFD_CLOEXEC);

        if (file >= 0) {
            if (ftruncate(file, 16) == 0) {
                wp_image_description_info_v1_send_icc_file(information, file, 16);
            }
            close(file);
        }
    }

    wp_image_description_info_v1_send_primaries(information, 708000, 292000, 170000, 797000, 131000, 46000, 312700, 329000);
    wp_image_description_info_v1_send_primaries_named(information, WP_COLOR_MANAGER_V1_PRIMARIES_BT2020);
    wp_image_description_info_v1_send_tf_power(information, 22000);
    wp_image_description_info_v1_send_tf_named(information, WP_COLOR_MANAGER_V1_TRANSFER_FUNCTION_GAMMA22);
    wp_image_description_info_v1_send_luminances(information, 50, luminance_max, luminance_reference);
    wp_image_description_info_v1_send_target_primaries(information, 640000, 330000, 300000, 600000, 150000, 60000, 312700, 329000);
    if (luminance_target_max != 0) {
        wp_image_description_info_v1_send_target_luminance(information, 50, luminance_target_max);
    }
    wp_image_description_info_v1_send_target_max_cll(information, luminance_max);
    wp_image_description_info_v1_send_target_max_fall(information, luminance_reference);
    wp_image_description_info_v1_send_done(information);
    wl_resource_destroy(information);
}

static const struct wp_image_description_v1_interface description_implementation = {
    .destroy = destroy_request,
    .get_information = description_get_information,
};

static void feedback_get_preferred(struct wl_client *client, struct wl_resource *feedback, uint32_t id)
{
    struct wl_resource *description = wl_resource_create(client, &wp_image_description_v1_interface,
        wl_resource_get_version(feedback), id);

    if (description == NULL) {
        wl_client_post_no_memory(client);
        return;
    }

    wl_resource_set_implementation(description, &description_implementation, NULL, unlink_resource);
    wl_list_insert(&descriptions, wl_resource_get_link(description));
    if (describe == DESCRIBE_FAILED) {
        wp_image_description_v1_send_failed(description, WP_IMAGE_DESCRIPTION_V1_CAUSE_LOW_VERSION, "not this time");
    } else if (describe != DESCRIBE_SILENT) {
        wp_image_description_v1_send_ready(description, identity);
    }
}

static const struct wp_color_management_surface_feedback_v1_interface feedback_implementation = {
    .destroy = destroy_request,
    .get_preferred = feedback_get_preferred,
    .get_preferred_parametric = feedback_get_preferred,
};

static void manager_get_surface_feedback(struct wl_client *client, struct wl_resource *manager, uint32_t id,
    struct wl_resource *surface)
{
    struct wl_resource *feedback = wl_resource_create(client, &wp_color_management_surface_feedback_v1_interface,
        wl_resource_get_version(manager), id);

    (void)surface;
    if (feedback == NULL) {
        wl_client_post_no_memory(client);
        return;
    }

    wl_resource_set_implementation(feedback, &feedback_implementation, NULL, unlink_resource);
    wl_list_insert(&feedbacks, wl_resource_get_link(feedback));
}

/* The requests no client of these tests sends: a client that does has a wrong idea of the protocol, and is told. */
static void manager_unsupported(struct wl_client *client, struct wl_resource *manager, uint32_t id)
{
    (void)client;
    (void)id;
    wl_resource_post_error(manager, WP_COLOR_MANAGER_V1_ERROR_UNSUPPORTED_FEATURE, "not in this stand-in");
}

static void manager_unsupported_of(struct wl_client *client, struct wl_resource *manager, uint32_t id,
    struct wl_resource *of)
{
    (void)of;
    manager_unsupported(client, manager, id);
}

static const struct wp_color_manager_v1_interface manager_implementation = {
    .destroy = destroy_request,
    .get_output = manager_unsupported_of,
    .get_surface = manager_unsupported_of,
    .get_surface_feedback = manager_get_surface_feedback,
    .create_icc_creator = manager_unsupported,
    .create_parametric_creator = manager_unsupported,
    .create_windows_scrgb = manager_unsupported,
};

static void bind_colour_manager(struct wl_client *client, void *data, uint32_t version, uint32_t id)
{
    struct wl_resource *manager = wl_resource_create(client, &wp_color_manager_v1_interface, (int)version, id);

    (void)data;
    if (manager == NULL) {
        wl_client_post_no_memory(client);
        return;
    }

    wl_resource_set_implementation(manager, &manager_implementation, NULL, unlink_resource);
    wl_list_insert(&colour_managers, wl_resource_get_link(manager));
    wp_color_manager_v1_send_supported_intent(manager, WP_COLOR_MANAGER_V1_RENDER_INTENT_PERCEPTUAL);
    wp_color_manager_v1_send_supported_feature(manager, WP_COLOR_MANAGER_V1_FEATURE_PARAMETRIC);
    wp_color_manager_v1_send_supported_tf_named(manager, WP_COLOR_MANAGER_V1_TRANSFER_FUNCTION_ST2084_PQ);
    wp_color_manager_v1_send_supported_primaries_named(manager, WP_COLOR_MANAGER_V1_PRIMARIES_BT2020);
    wp_color_manager_v1_send_done(manager);
}

static void obey(char *line)
{
    char command[32] = "";
    char original[256];
    int index = 0;
    int consumed = 0;
    struct seat *seat;
    struct wl_resource *resource;

    snprintf(original, sizeof original, "%s", line);
    if (sscanf(line, "%31s %d%n", command, &index, &consumed) < 1) {
        return;
    }

    if (strcmp(command, "quit") == 0) {
        running = 0;
        acknowledge(original);
        return;
    }

    if (index < 0 || index >= SEATS) {
        printf("error %s\n", original);
        fflush(stdout);
        return;
    }

    seat = &seats[index];
    line += consumed;
    if (strcmp(command, "enter") == 0) {
        long code;
        char *end;
        memset(seat->down, 0, sizeof seat->down);
        for (code = strtol(line, &end, 10); end != line; line = end, code = strtol(line, &end, 10)) {
            if (code > 0 && code < KEYS) {
                seat->down[code] = 1;
            }
        }

        seat->focused = 1;
        wl_resource_for_each(resource, &seat->keyboards) {
            if (receives_keys(resource)) {
                send_enter(seat, resource);
            }
        }
    } else if (strcmp(command, "leave") == 0) {
        uint32_t serial = wl_display_next_serial(display);
        seat->focused = 0;
        memset(seat->down, 0, sizeof seat->down);
        wl_resource_for_each(resource, &seat->keyboards) {
            struct wl_resource *surface = surface_of(wl_resource_get_client(resource));
            if (surface != NULL && receives_keys(resource) && !overlay_keys()) {
                wl_keyboard_send_leave(resource, serial, surface);
            }
        }
    } else if (strcmp(command, "key") == 0) {
        unsigned code = 0, state = 0;
        if (sscanf(line, "%u %u", &code, &state) == 2) {
            send_key(seat, code, state);
        }
    } else if (strcmp(command, "burst") == 0) {
        unsigned code = 0, times = 0;
        if (sscanf(line, "%u %u", &code, &times) == 2) {
            for (unsigned i = 0; i < times; i++) {
                send_key(seat, code, WL_KEYBOARD_KEY_STATE_PRESSED);
                send_key(seat, code, WL_KEYBOARD_KEY_STATE_RELEASED);
                wl_display_flush_clients(display);
                wait_for_readers();
            }
        }
    } else if (strcmp(command, "modifiers") == 0) {
        unsigned mask = 0;
        uint32_t serial = wl_display_next_serial(display);
        sscanf(line, "%u", &mask);
        wl_resource_for_each(resource, &seat->keyboards) {
            wl_keyboard_send_modifiers(resource, serial, mask, 0, 0, 0);
        }
    } else if (strcmp(command, "keymap") == 0) {
        wl_resource_for_each(resource, &seat->keyboards) {
            send_keymap(resource);
        }
    } else if (strcmp(command, "caps") == 0) {
        unsigned on = 0;
        sscanf(line, "%u", &on);
        seat->capabilities = on ? WL_SEAT_CAPABILITY_KEYBOARD : 0;
        wl_resource_for_each(resource, &seat->resources) {
            wl_seat_send_capabilities(resource, seat->capabilities);
        }
    } else if (strcmp(command, "pcaps") == 0) {
        unsigned mask = 0;
        sscanf(line, "%u", &mask);
        seat->capabilities = mask & (WL_SEAT_CAPABILITY_KEYBOARD | WL_SEAT_CAPABILITY_POINTER);
        wl_resource_for_each(resource, &seat->resources) {
            wl_seat_send_capabilities(resource, seat->capabilities);
        }
    } else if (strcmp(command, "pointer-enter") == 0) {
        seat->pointer_surface = 0;
        if (sscanf(line, "%lf %lf %d", &seat->pointer_x, &seat->pointer_y, &seat->pointer_surface) >= 2) {
            seat->pointer_inside = 1;
            wl_resource_for_each(resource, &seat->pointers) {
                if (receives(resource) && overlay == NULL) {
                    send_pointer_enter(seat, resource);
                }
            }
        }
    } else if (strcmp(command, "pointer-leave") == 0) {
        uint32_t serial = wl_display_next_serial(display);
        seat->pointer_inside = 0;
        wl_resource_for_each(resource, &seat->pointers) {
            struct wl_resource *surface = nth_surface_of(wl_resource_get_client(resource), seat->pointer_surface);
            if (surface != NULL && receives(resource) && overlay == NULL) {
                wl_pointer_send_leave(resource, serial, surface);
                pointer_frame(resource);
            }
        }
    } else if (strcmp(command, "motion") == 0) {
        if (sscanf(line, "%lf %lf", &seat->pointer_x, &seat->pointer_y) == 2) {
            clock_ms++;
            wl_resource_for_each(resource, &seat->pointers) {
                if (receives(resource)) {
                    wl_pointer_send_motion(resource, clock_ms, wl_fixed_from_double(seat->pointer_x), wl_fixed_from_double(seat->pointer_y));
                    pointer_frame(resource);
                }
            }
        }
    } else if (strcmp(command, "button") == 0) {
        unsigned code = 0, state = 0;
        if (sscanf(line, "%u %u", &code, &state) == 2) {
            uint32_t serial = wl_display_next_serial(display);
            clock_ms++;
            wl_resource_for_each(resource, &seat->pointers) {
                if (receives(resource)) {
                    wl_pointer_send_button(resource, serial, clock_ms, code, state);
                    pointer_frame(resource);
                }
            }
        }
    } else if (strcmp(command, "axis") == 0) {
        double value = 0;
        int notches120 = 0;
        if (sscanf(line, "%lf %d", &value, &notches120) >= 1) {
            clock_ms++;
            wl_resource_for_each(resource, &seat->pointers) {
                int version = wl_resource_get_version(resource);
                if (!receives(resource)) {
                    continue;
                }
                if (notches120 != 0 && version >= WL_POINTER_AXIS_VALUE120_SINCE_VERSION) {
                    wl_pointer_send_axis_value120(resource, WL_POINTER_AXIS_VERTICAL_SCROLL, notches120);
                } else if (notches120 != 0 && version >= WL_POINTER_AXIS_DISCRETE_SINCE_VERSION) {
                    wl_pointer_send_axis_discrete(resource, WL_POINTER_AXIS_VERTICAL_SCROLL, notches120 / 120);
                }
                wl_pointer_send_axis(resource, clock_ms, WL_POINTER_AXIS_VERTICAL_SCROLL, wl_fixed_from_double(value));
                pointer_frame(resource);
            }
        }
    } else if (strcmp(command, "await-pointers") == 0) {
        if (sscanf(line, "%d", &awaited_pointers.pointer_count) == 1) {
            awaited_pointers.active = 1;
            awaited_pointers.seat = index;
            snprintf(awaited_pointers.line, sizeof awaited_pointers.line, "%s", original);
            answer_awaited_pointers();
        }
        return;
    } else if (strcmp(command, "await-surfaces") == 0) {
        if (sscanf(line, "%d", &awaited_surfaces.surface_count) == 1) {
            awaited_surfaces.active = 1;
            snprintf(awaited_surfaces.line, sizeof awaited_surfaces.line, "%s", original);
            answer_awaited_surfaces();
        }
        return;
    } else if (strcmp(command, "colour") == 0) {
        char word[16] = "";

        sscanf(line, "%15s", word);
        if (strcmp(word, "on") == 0 && colour_global == NULL) {
            colour_global = wl_global_create(display, &wp_color_manager_v1_interface, 1, NULL, bind_colour_manager);
        } else if (strcmp(word, "off") == 0 && colour_global != NULL) {
            wl_global_destroy(colour_global);
            colour_global = NULL;
        }
    } else if (strcmp(command, "luminance") == 0) {
        if (sscanf(line, "%u %u %u", &luminance_max, &luminance_reference, &luminance_target_max) != 3) {
            printf("error %s\n", original);
            fflush(stdout);
            return;
        }

        identity++;
        wl_resource_for_each(resource, &feedbacks) {
            wp_color_management_surface_feedback_v1_send_preferred_changed(resource, identity);
        }
    } else if (strcmp(command, "describe") == 0) {
        char word[16] = "";

        sscanf(line, "%15s", word);
        describe = strcmp(word, "failed") == 0 ? DESCRIBE_FAILED
            : strcmp(word, "icc") == 0 ? DESCRIBE_ICC
            : strcmp(word, "silent") == 0 ? DESCRIBE_SILENT
            : DESCRIBE_READY;
    } else if (strcmp(command, "await-colour") == 0) {
        if (sscanf(line, "%d %d", &awaited_colour.feedback_count, &awaited_colour.description_count) == 2) {
            awaited_colour.active = 1;
            snprintf(awaited_colour.line, sizeof awaited_colour.line, "%s", original);
            answer_awaited_colour();
        }
        return;
    } else if (strcmp(command, "relative") == 0) {
        double dx = 0, dy = 0;
        if (sscanf(line, "%lf %lf", &dx, &dy) == 2) {
            clock_ms++;
            wl_resource_for_each(resource, &relatives) {
                if (receives(resource)) {
                    zwp_relative_pointer_v1_send_relative_motion(resource, 0, clock_ms * 1000u, wl_fixed_from_double(dx), wl_fixed_from_double(dy),
                                                                 wl_fixed_from_double(dx), wl_fixed_from_double(dy));
                }
            }
            wl_resource_for_each(resource, &seat->pointers) {
                if (receives(resource)) {
                    pointer_frame(resource);
                }
            }
        }
    } else if (strcmp(command, "shell") == 0) {
        char word[8] = "";
        sscanf(line, "%7s", word);
        if (strcmp(word, "on") == 0 && shell_global == NULL) {
            shell_global = wl_global_create(display, &zwlr_layer_shell_v1_interface, 4, NULL, bind_shell);
        } else if (strcmp(word, "off") == 0 && shell_global != NULL) {
            wl_global_destroy(shell_global);
            shell_global = NULL;
        }
    } else if (strcmp(command, "await-overlay") == 0) {
        if (sscanf(line, "%d", &awaited_overlay.mapped) == 1) {
            awaited_overlay.mapped = awaited_overlay.mapped != 0;
            awaited_overlay.active = 1;
            snprintf(awaited_overlay.line, sizeof awaited_overlay.line, "%s", original);
            answer_awaited_overlay();
        }
        return;
    } else if (strcmp(command, "overlay") == 0) {
        int locked = 0;
        if (overlay_keys()) {
            wl_resource_for_each(resource, &locks) {
                locked |= wl_resource_get_user_data(resource) == overlay->surface;
            }
        }
        wl_display_flush_clients(display);
        printf("ok overlay %d mapped=%d keys=%d locked=%d hidden=%d width=%d height=%d layer=%u anchor=%u zone=%d layers=%d\n", index,
               overlay != NULL, overlay_keys(), locked, overlay != NULL && cursor_hidden,
               overlay != NULL && overlay->surface != NULL ? overlay->surface->view_width : 0,
               overlay != NULL && overlay->surface != NULL ? overlay->surface->view_height : 0,
               overlay != NULL ? overlay->layer_value : 0, overlay != NULL ? overlay->anchor : 0, overlay != NULL ? overlay->zone : 0,
               wl_list_length(&layers));
        fflush(stdout);
        return;
    } else if (strcmp(command, "close-overlay") == 0) {
        struct layer *layer;
        wl_list_for_each(layer, &layers, link) {
            zwlr_layer_surface_v1_send_closed(layer->resource);
        }
    } else if (strcmp(command, "remove") == 0) {
        if (seat->global != NULL) {
            wl_global_destroy(seat->global);
            seat->global = NULL;
        }
    } else if (strcmp(command, "add") == 0) {
        int version = wl_seat_interface.version;
        sscanf(line, "%d", &version);
        if (version < 1 || version > wl_seat_interface.version) {
            version = wl_seat_interface.version;
        }

        if (seat->global == NULL) {
            seat->capabilities = WL_SEAT_CAPABILITY_KEYBOARD;
            seat->focused = 0;
            seat->pointer_inside = 0;
            memset(seat->down, 0, sizeof seat->down);
            seat->global = wl_global_create(display, &wl_seat_interface, version, seat, bind_seat);
        }
    } else if (strcmp(command, "count") == 0) {
        wl_display_flush_clients(display);
        printf("ok count %d seats=%d keyboards=%d\n", index, count(&seat->resources), count(&seat->keyboards));
        fflush(stdout);
        return;
    } else if (strcmp(command, "await") == 0) {
        if (sscanf(line, "%d %d", &awaited.seat_count, &awaited.keyboard_count) == 2) {
            awaited.active = 1;
            awaited.seat = index;
            snprintf(awaited.line, sizeof awaited.line, "%s", original);
            answer_awaited();
        }

        return;
    } else {
        printf("error %s\n", original);
        fflush(stdout);
        return;
    }

    acknowledge(original);
}

/* Standard input, a line at a time. Its end is the test going away: so does this. */
static int on_input(int fd, uint32_t mask, void *data)
{
    static char buffer[4096];
    static size_t used;
    ssize_t got;
    char *start;
    char *newline;
    (void)mask;
    (void)data;

    got = read(fd, buffer + used, sizeof buffer - used - 1);
    if (got <= 0) {
        if (got < 0 && (errno == EINTR || errno == EAGAIN)) {
            return 0;
        }

        running = 0;
        return 0;
    }

    used += (size_t)got;
    buffer[used] = '\0';
    start = buffer;
    while ((newline = strchr(start, '\n')) != NULL) {
        *newline = '\0';
        obey(start);
        start = newline + 1;
    }

    used = strlen(start);
    memmove(buffer, start, used);
    if (used == sizeof buffer - 1) {
        used = 0; /* a line longer than the buffer is not a command */
    }

    return 0;
}

int main(int argc, char **argv)
{
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    struct wl_event_loop *loop;
    int listening;

    if (argc != 2 || strlen(argv[1]) >= sizeof address.sun_path) {
        fprintf(stderr, "usage: wayland-keys <socket path, shorter than %zu bytes>\n", sizeof address.sun_path);
        return 2;
    }

    strcpy(address.sun_path, argv[1]);
    unlink(argv[1]);
    listening = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (listening < 0 || bind(listening, (struct sockaddr *)&address, sizeof address) != 0 || listen(listening, 8) != 0) {
        perror("wayland-keys: socket");
        return 1;
    }

    display = wl_display_create();
    if (display == NULL || wl_display_add_socket_fd(display, listening) != 0) {
        fprintf(stderr, "wayland-keys: no display\n");
        return 1;
    }

    wl_list_init(&surfaces);
    wl_list_init(&layers);
    wl_list_init(&viewports);
    wl_list_init(&locks);
    wl_list_init(&relatives);
    wl_list_init(&colour_managers);
    wl_list_init(&feedbacks);
    wl_list_init(&descriptions);
    for (int i = 0; i < SEATS; i++) {
        seats[i].index = i;
        wl_list_init(&seats[i].resources);
        wl_list_init(&seats[i].keyboards);
        wl_list_init(&seats[i].pointers);
    }

    wl_global_create(display, &wl_compositor_interface, 4, NULL, bind_compositor);
    if (wl_display_init_shm(display) != 0) {
        fprintf(stderr, "wayland-keys: no wl_shm\n");
        return 1;
    }
    shell_global = wl_global_create(display, &zwlr_layer_shell_v1_interface, 4, NULL, bind_shell);
    wl_global_create(display, &wp_viewporter_interface, 1, NULL, bind_viewporter);
    wl_global_create(display, &zwp_pointer_constraints_v1_interface, 1, NULL, bind_constraints);
    wl_global_create(display, &zwp_relative_pointer_manager_v1_interface, 1, NULL, bind_relative);
    seats[0].capabilities = WL_SEAT_CAPABILITY_KEYBOARD;
    seats[0].global = wl_global_create(display, &wl_seat_interface, wl_seat_interface.version, &seats[0], bind_seat);

    loop = wl_display_get_event_loop(display);
    wl_event_loop_add_fd(loop, STDIN_FILENO, WL_EVENT_READABLE, on_input, NULL);
    printf("ready\n");
    fflush(stdout);

    while (running) {
        answer_awaited();
        answer_awaited_pointers();
        answer_awaited_surfaces();
        answer_awaited_colour();
        answer_awaited_overlay();
        wl_display_flush_clients(display);
        wl_event_loop_dispatch(loop, -1);
    }

    wl_display_destroy_clients(display);
    wl_display_destroy(display);
    unlink(argv[1]);
    return 0;
}
