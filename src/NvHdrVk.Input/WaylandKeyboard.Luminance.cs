using System.Runtime.InteropServices;
using NvHdrVk.Core.Color;
using NvHdrVk.Input.Interop;

namespace NvHdrVk.Input;

/// <content>
/// What the compositor says of the display a surface is on, by the colour-management protocol
/// (<c>wp_color_manager_v1</c>, version 1 of it): the description the compositor prefers for the surface, of which
/// only the luminances are kept. It is asked on the listener's own queue, when the compositor has the protocol and
/// the keyboard was made for a surface, and asked again whenever the compositor says the preference has changed (the
/// window moved to another display, the desktop's brightness was changed).
/// <para>
/// libwayland describes the core protocol only, so the four interfaces used here are described by tables made here,
/// once, in unmanaged memory, to the letter of the protocol's XML: a wrong signature is a connection the library
/// ends, the game's part of it included. The stand-in compositor of the tests is built from the XML itself by
/// wayland-scanner, so the two are checked against each other.
/// </para>
/// </content>
public sealed unsafe partial class WaylandKeyboard
{
    private const uint ManagerDestroy = 0;
    private const uint ManagerGetSurfaceFeedback = 3;
    private const uint FeedbackDestroy = 0;
    private const uint FeedbackGetPreferred = 1;
    private const uint DescriptionDestroy = 0;
    private const uint DescriptionGetInformation = 1;

    private static WlInterface* _managerInterface;
    private static WlInterface* _feedbackInterface;
    private static WlInterface* _descriptionInterface;
    private static WlInterface* _informationInterface;
    private static void** _feedbackListener;
    private static void** _descriptionListener;
    private static void** _informationListener;

    /// <summary>The game's <c>wl_surface*</c> this keyboard is for; 0 when none was said, and once disposed.</summary>
    private nint _surfacePointer;

    /// <summary>What is asked about the surface, once the compositor is known to have the protocol.</summary>
    private SurfaceWatch* _watch;

    /// <summary>One surface whose preferred description is followed.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SurfaceWatch
    {
        public Listener* Owner;
        public SurfaceWatch* Next;

        /// <summary>The surface's <c>wp_color_management_surface_feedback_v1</c>.</summary>
        public void* Feedback;

        /// <summary>
        /// Not zero once the keyboard it was made for has been given up with the display left as it is: the surface
        /// may be gone, and a request on the feedback of a surface that is gone is a protocol error, which would end
        /// the game's connection. Nothing is asked for it again.
        /// </summary>
        public int Left;

        /// <summary>The <c>wp_image_description_v1</c> being asked about, until its information is done.</summary>
        public void* Description;

        /// <summary>Its <c>wp_image_description_info_v1</c>, until <c>done</c>.</summary>
        public void* Information;

        /// <summary>What the information being read has said so far.</summary>
        public uint PendingMax;
        public uint PendingReference;
        public uint PendingTargetMax;

        /// <summary>What the last information that was read to its end said: nits. 0 while none has been.</summary>
        public uint MaxNits;
        public uint ReferenceNits;
    }

    /// <summary>Whether the compositor of this keyboard's display has the colour-management protocol. For tests.</summary>
    internal bool HasColourManager => Volatile.Read(ref _connection) is { } connection && connection.HasColourManager;

    private static bool IsColourManager(byte* interfaceName)
    {
        var manager = "wp_color_manager_v1\0"u8;
        for (var i = 0; i < manager.Length; i++)
        {
            if (interfaceName[i] != manager[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Called with the tables' lock held, once.</summary>
    private static void MakeColourTables()
    {
        // The interfaces. A new object's interface is the first entry of its message's types; every other entry is
        // null, which is what an argument that is no object has, and what an object of no stated interface may have.
        var information = WaylandProtocol.Interface("wp_image_description_info_v1\0"u8, 0, 11);
        WaylandProtocol.Message(information->Events, 0, "done\0"u8, "\0"u8, null);
        WaylandProtocol.Message(information->Events, 1, "icc_file\0"u8, "hu\0"u8, null);
        WaylandProtocol.Message(information->Events, 2, "primaries\0"u8, "iiiiiiii\0"u8, null);
        WaylandProtocol.Message(information->Events, 3, "primaries_named\0"u8, "u\0"u8, null);
        WaylandProtocol.Message(information->Events, 4, "tf_power\0"u8, "u\0"u8, null);
        WaylandProtocol.Message(information->Events, 5, "tf_named\0"u8, "u\0"u8, null);
        WaylandProtocol.Message(information->Events, 6, "luminances\0"u8, "uuu\0"u8, null);
        WaylandProtocol.Message(information->Events, 7, "target_primaries\0"u8, "iiiiiiii\0"u8, null);
        WaylandProtocol.Message(information->Events, 8, "target_luminance\0"u8, "uu\0"u8, null);
        WaylandProtocol.Message(information->Events, 9, "target_max_cll\0"u8, "u\0"u8, null);
        WaylandProtocol.Message(information->Events, 10, "target_max_fall\0"u8, "u\0"u8, null);

        var description = WaylandProtocol.Interface("wp_image_description_v1\0"u8, 2, 2);
        WaylandProtocol.Message(description->Methods, 0, "destroy\0"u8, "\0"u8, null);
        WaylandProtocol.Message(description->Methods, 1, "get_information\0"u8, "n\0"u8, information);
        WaylandProtocol.Message(description->Events, 0, "failed\0"u8, "us\0"u8, null);
        WaylandProtocol.Message(description->Events, 1, "ready\0"u8, "u\0"u8, null);

        var feedback = WaylandProtocol.Interface("wp_color_management_surface_feedback_v1\0"u8, 3, 1);
        WaylandProtocol.Message(feedback->Methods, 0, "destroy\0"u8, "\0"u8, null);
        WaylandProtocol.Message(feedback->Methods, 1, "get_preferred\0"u8, "n\0"u8, description);
        WaylandProtocol.Message(feedback->Methods, 2, "get_preferred_parametric\0"u8, "n\0"u8, description);
        WaylandProtocol.Message(feedback->Events, 0, "preferred_changed\0"u8, "u\0"u8, null);

        // The manager's other requests are never sent; they are described because a request's number is its place.
        var manager = WaylandProtocol.Interface("wp_color_manager_v1\0"u8, 7, 5);
        WaylandProtocol.Message(manager->Methods, 0, "destroy\0"u8, "\0"u8, null);
        WaylandProtocol.Message(manager->Methods, 1, "get_output\0"u8, "no\0"u8, null);
        WaylandProtocol.Message(manager->Methods, 2, "get_surface\0"u8, "no\0"u8, null);
        WaylandProtocol.Message(manager->Methods, 3, "get_surface_feedback\0"u8, "no\0"u8, feedback);
        WaylandProtocol.Message(manager->Methods, 4, "create_icc_creator\0"u8, "n\0"u8, null);
        WaylandProtocol.Message(manager->Methods, 5, "create_parametric_creator\0"u8, "n\0"u8, null);
        WaylandProtocol.Message(manager->Methods, 6, "create_windows_scrgb\0"u8, "n\0"u8, description);
        WaylandProtocol.Message(manager->Events, 0, "supported_intent\0"u8, "u\0"u8, null);
        WaylandProtocol.Message(manager->Events, 1, "supported_feature\0"u8, "u\0"u8, null);
        WaylandProtocol.Message(manager->Events, 2, "supported_tf_named\0"u8, "u\0"u8, null);
        WaylandProtocol.Message(manager->Events, 3, "supported_primaries_named\0"u8, "u\0"u8, null);
        WaylandProtocol.Message(manager->Events, 4, "done\0"u8, "\0"u8, null);

        // The listeners: each event's handler, in the protocol's order, with the C signature of the event.
        var table = (void**)NativeMemory.AllocZeroed(14, (nuint)sizeof(void*));
        table[0] = (delegate* unmanaged<void*, void*, uint, void>)&OnPreferredChanged;
        table[1] = (delegate* unmanaged<void*, void*, uint, byte*, void>)&OnDescriptionFailed;
        table[2] = (delegate* unmanaged<void*, void*, uint, void>)&OnDescriptionReady;
        table[3] = (delegate* unmanaged<void*, void*, void>)&OnInformationDone;
        table[4] = (delegate* unmanaged<void*, void*, int, uint, void>)&OnInformationIccFile;
        table[5] = (delegate* unmanaged<void*, void*, int, int, int, int, int, int, int, int, void>)&OnInformationPrimaries;
        table[6] = (delegate* unmanaged<void*, void*, uint, void>)&OnInformationNumber;
        table[7] = (delegate* unmanaged<void*, void*, uint, void>)&OnInformationNumber;
        table[8] = (delegate* unmanaged<void*, void*, uint, void>)&OnInformationNumber;
        table[9] = (delegate* unmanaged<void*, void*, uint, uint, uint, void>)&OnInformationLuminances;
        table[10] = (delegate* unmanaged<void*, void*, int, int, int, int, int, int, int, int, void>)&OnInformationPrimaries;
        table[11] = (delegate* unmanaged<void*, void*, uint, uint, void>)&OnInformationTargetLuminance;
        table[12] = (delegate* unmanaged<void*, void*, uint, void>)&OnInformationNumber;
        table[13] = (delegate* unmanaged<void*, void*, uint, void>)&OnInformationNumber;
        _feedbackListener = table;
        _descriptionListener = table + 1;
        _informationListener = table + 3;

        _informationInterface = information;
        _descriptionInterface = description;
        _feedbackInterface = feedback;
        _managerInterface = manager;
    }

    /// <summary><c>wl_registry.global</c> for the colour manager: bound once, at version 1.</summary>
    private static void BindColourManager(WaylandClient wl, Listener* listener, void* registry, uint name)
    {
        if (listener->ColourManager != null || _managerInterface == null)
        {
            return;
        }

        var arguments = stackalloc WlArgument[4];
        arguments[0].UInt = name;
        arguments[1].String = _managerInterface->Name;
        arguments[2].UInt = 1;
        arguments[3].Object = null;
        listener->ColourManager = wl.ProxyMarshalArrayFlags(registry, RegistryBind, _managerInterface, 1, 0, arguments);
        if (listener->ColourManager != null)
        {
            listener->ColourManagerName = name;
            listener->NeedFlush = 1;
        }
    }

    /// <summary>
    /// The colour manager is gone, or everything on the display is being destroyed: what was made through it goes
    /// too. The watches stay, knowing nothing, for the keyboards that own them.
    /// </summary>
    private static void DropColourManager(WaylandClient wl, Listener* listener, bool send)
    {
        for (var watch = listener->Watches; watch != null; watch = watch->Next)
        {
            Unwatch(wl, watch, send);
        }

        if (listener->ColourManager != null)
        {
            Destroy(wl, listener->ColourManager, ManagerDestroy, send);
            listener->ColourManager = null;
            listener->ColourManagerName = 0;
        }
    }

    /// <summary>Sends an object's destructor, or where nothing may be sent only forgets the object.</summary>
    private static void Destroy(WaylandClient wl, void* proxy, uint destructor, bool send)
    {
        if (send)
        {
            WlArgument none = default;
            _ = wl.ProxyMarshalArrayFlags(proxy, destructor, null, wl.ProxyGetVersion(proxy), WaylandClient.MarshalDestroy, &none);
        }
        else
        {
            wl.ProxyDestroy(proxy);
        }
    }

    /// <summary>Starts following a surface, which is alive: the caller's promise.</summary>
    private static void Watch(WaylandClient wl, Listener* listener, SurfaceWatch* watch, void* surface)
    {
        // wp_color_manager_v1.get_surface_feedback(new_id, surface).
        var arguments = stackalloc WlArgument[2];
        arguments[0].Object = null;
        arguments[1].Object = surface;
        watch->Feedback = wl.ProxyMarshalArrayFlags(listener->ColourManager, ManagerGetSurfaceFeedback, _feedbackInterface, 1, 0, arguments);
        if (watch->Feedback == null)
        {
            return;
        }

        _ = wl.ProxyAddListener(watch->Feedback, _feedbackListener, watch);
        listener->NeedFlush = 1;
        Ask(wl, watch);
    }

    /// <summary>Lets go of what was made for a surface. What was learned of it is forgotten.</summary>
    private static void Unwatch(WaylandClient wl, SurfaceWatch* watch, bool send)
    {
        DropDescription(wl, watch, send);
        if (watch->Feedback != null)
        {
            Destroy(wl, watch->Feedback, FeedbackDestroy, send);
            watch->Feedback = null;
            if (send)
            {
                watch->Owner->NeedFlush = 1;
            }
        }

        watch->MaxNits = 0;
        watch->ReferenceNits = 0;
    }

    /// <summary>Asks what the compositor prefers for the surface now; an answer still on its way is no longer wanted.</summary>
    private static void Ask(WaylandClient wl, SurfaceWatch* watch)
    {
        DropDescription(wl, watch, send: true);

        // wp_color_management_surface_feedback_v1.get_preferred(new_id).
        WlArgument argument = default;
        watch->Description = wl.ProxyMarshalArrayFlags(watch->Feedback, FeedbackGetPreferred, _descriptionInterface, 1, 0, &argument);
        if (watch->Description != null)
        {
            _ = wl.ProxyAddListener(watch->Description, _descriptionListener, watch);
        }

        watch->Owner->NeedFlush = 1;
    }

    private static void DropDescription(WaylandClient wl, SurfaceWatch* watch, bool send)
    {
        if (watch->Information != null)
        {
            // It has no request: the compositor's side goes with its last event, whether or not this one hears it.
            wl.ProxyDestroy(watch->Information);
            watch->Information = null;
        }

        if (watch->Description != null)
        {
            Destroy(wl, watch->Description, DescriptionDestroy, send);
            watch->Description = null;
            if (send)
            {
                watch->Owner->NeedFlush = 1;
            }
        }
    }

    /// <summary><c>preferred_changed</c>: the surface is on another display, or the display is set otherwise.</summary>
    [UnmanagedCallersOnly]
    private static void OnPreferredChanged(void* data, void* proxy, uint identity)
    {
        var watch = (SurfaceWatch*)data;
        if (watch != null && watch->Feedback != null && watch->Left == 0 && WaylandClient.Loaded is { } wl)
        {
            Ask(wl, watch);
        }
    }

    /// <summary><c>failed</c>: no description is to be had this time. What was known stays.</summary>
    [UnmanagedCallersOnly]
    private static void OnDescriptionFailed(void* data, void* proxy, uint cause, byte* message)
    {
        var watch = (SurfaceWatch*)data;
        if (watch != null && watch->Description == proxy && WaylandClient.Loaded is { } wl)
        {
            DropDescription(wl, watch, send: true);
        }
    }

    /// <summary><c>ready</c>: the description can be asked what it says.</summary>
    [UnmanagedCallersOnly]
    private static void OnDescriptionReady(void* data, void* proxy, uint identity)
    {
        var watch = (SurfaceWatch*)data;
        if (watch == null || watch->Description != proxy || watch->Information != null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        // wp_image_description_v1.get_information(new_id).
        WlArgument argument = default;
        watch->PendingMax = 0;
        watch->PendingReference = 0;
        watch->PendingTargetMax = 0;
        watch->Information = wl.ProxyMarshalArrayFlags(proxy, DescriptionGetInformation, _informationInterface, 1, 0, &argument);
        if (watch->Information != null)
        {
            _ = wl.ProxyAddListener(watch->Information, _informationListener, watch);
        }

        watch->Owner->NeedFlush = 1;
    }

    /// <summary>
    /// <c>done</c>: everything has been said. The brightest the display shows is the target's where one was stated
    /// (the display the description is for) and the colour volume's otherwise.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void OnInformationDone(void* data, void* proxy)
    {
        var watch = (SurfaceWatch*)data;
        if (watch == null || watch->Information != proxy || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        watch->MaxNits = watch->PendingTargetMax != 0 ? watch->PendingTargetMax : watch->PendingMax;
        watch->ReferenceNits = watch->PendingReference;
        DropDescription(wl, watch, send: true);
    }

    /// <summary><c>icc_file</c>: a file nobody here reads. Its descriptor is this process's to close.</summary>
    [UnmanagedCallersOnly]
    private static void OnInformationIccFile(void* data, void* proxy, int descriptor, uint size)
    {
        if (descriptor >= 0)
        {
            _ = Libc.Close(descriptor);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnInformationPrimaries(void* data, void* proxy, int redX, int redY, int greenX, int greenY, int blueX, int blueY, int whiteX, int whiteY)
    {
    }

    /// <summary>The events of one number that are not kept: the named primaries and curve, the content light levels.</summary>
    [UnmanagedCallersOnly]
    private static void OnInformationNumber(void* data, void* proxy, uint value)
    {
    }

    /// <summary><c>luminances</c>: the least in ten-thousandths of a nit, the most and the reference white in nits.</summary>
    [UnmanagedCallersOnly]
    private static void OnInformationLuminances(void* data, void* proxy, uint min, uint max, uint reference)
    {
        var watch = (SurfaceWatch*)data;
        if (watch != null && watch->Information == proxy)
        {
            watch->PendingMax = max;
            watch->PendingReference = reference;
        }
    }

    /// <summary><c>target_luminance</c>: what the display the description is for reaches.</summary>
    [UnmanagedCallersOnly]
    private static void OnInformationTargetLuminance(void* data, void* proxy, uint min, uint max)
    {
        var watch = (SurfaceWatch*)data;
        if (watch != null && watch->Information == proxy)
        {
            watch->PendingTargetMax = max;
        }
    }

    private sealed partial class Connection
    {
        public bool HasColourManager
        {
            get
            {
                var has = false;
                if (Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
                {
                    has = _listener != null && _listener->ColourManager != null;
                    Volatile.Write(ref _busy, 0);
                }

                return has;
            }
        }

        /// <summary>
        /// Within a poll: the surface's watch is made when the compositor turns out to have the protocol, and what
        /// it has learned is handed over. The surface is read here and nowhere earlier: a keyboard that was
        /// disposed while this poll waited has none.
        /// </summary>
        private void Follow(Listener* listener, ref nint surface, ref SurfaceWatch* watch, ref DisplayLuminance luminance)
        {
            if (listener->Dead != 0)
            {
                luminance = default;
                return;
            }

            if (surface != 0 && listener->ColourManager != null && (watch == null || watch->Feedback == null))
            {
                if (watch == null)
                {
                    try
                    {
                        watch = (SurfaceWatch*)NativeMemory.AllocZeroed((nuint)sizeof(SurfaceWatch));
                    }
                    catch (OutOfMemoryException)
                    {
                        return;
                    }

                    watch->Owner = listener;
                    watch->Next = listener->Watches;
                    listener->Watches = watch;
                }

                Watch(_wl, listener, watch, (void*)surface);
                Flush(_wl, listener);
            }

            luminance = watch == null ? default : new DisplayLuminance(watch->MaxNits, watch->ReferenceNits);
        }

        /// <summary>
        /// A keyboard is disposed: its surface is never named again, and what was made for it is destroyed, unless
        /// the display is to be left alone (<paramref name="leave"/>), in which case it is only never looked at
        /// again. A poll that is under way is waited for: when this returns, the surface may be destroyed.
        /// </summary>
        public void Forget(ref nint surface, ref SurfaceWatch* watch, bool leave)
        {
            if (ForkCanary.InChild)
            {
                surface = 0;
                watch = null;
                return;
            }

            var wait = default(SpinWait);
            while (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                wait.SpinOnce();
            }

            surface = 0;
            var listener = _listener;
            if (watch != null && listener != null && !leave)
            {
                Unwatch(_wl, watch, send: listener->Dead == 0);
                for (var link = &listener->Watches; *link != null; link = &(*link)->Next)
                {
                    if (*link == watch)
                    {
                        *link = watch->Next;
                        break;
                    }
                }

                NativeMemory.Free(watch);
                Flush(_wl, listener);
            }
            else if (watch != null)
            {
                // Left where it is, with its objects: another keyboard on this display may still hear of it.
                watch->Left = 1;
            }

            watch = null;
            Volatile.Write(ref _busy, 0);
        }
    }
}
