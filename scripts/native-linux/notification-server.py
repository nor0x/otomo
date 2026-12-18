#!/usr/bin/env python3
"""A stand-in notification server for the headless Linux test (NA-08, docs/guides/native-testing.md §4).

Owns org.freedesktop.Notifications on the test's private session bus (never the desktop's: it refuses to start when
DBUS_SESSION_BUS_ADDRESS is not under the work folder given as its second argument), records every Notify call as a
JSON line in the file given as its first argument, and shows nothing. For the test only, the interface
io.otomo.Test.Notifications has Click(id, action), which emits ActionInvoked(id, action) the way a notification
server does when the user clicks the notification (action "default") or one of its buttons.
"""
import json
import os
import signal
import sys

import gi
from gi.repository import Gio, GLib

try:
    gi.require_version("GLibUnix", "2.0")
    from gi.repository import GLibUnix

    signal_add = GLibUnix.signal_add
# GLib before 2.80 has no GLibUnix; GLib 2.80 (Ubuntu 24.04) has the namespace but not yet signal_add.
except (ValueError, ImportError, AttributeError):
    signal_add = GLib.unix_signal_add

INTROSPECTION = """
<node>
  <interface name="org.freedesktop.Notifications">
    <method name="GetCapabilities"><arg direction="out" type="as"/></method>
    <method name="Notify">
      <arg direction="in" type="s" name="app_name"/>
      <arg direction="in" type="u" name="replaces_id"/>
      <arg direction="in" type="s" name="app_icon"/>
      <arg direction="in" type="s" name="summary"/>
      <arg direction="in" type="s" name="body"/>
      <arg direction="in" type="as" name="actions"/>
      <arg direction="in" type="a{sv}" name="hints"/>
      <arg direction="in" type="i" name="expire_timeout"/>
      <arg direction="out" type="u"/>
    </method>
    <method name="CloseNotification"><arg direction="in" type="u"/></method>
    <method name="GetServerInformation">
      <arg direction="out" type="s"/><arg direction="out" type="s"/>
      <arg direction="out" type="s"/><arg direction="out" type="s"/>
    </method>
    <signal name="NotificationClosed"><arg type="u"/><arg type="u"/></signal>
    <signal name="ActionInvoked"><arg type="u"/><arg type="s"/></signal>
  </interface>
  <interface name="io.otomo.Test.Notifications">
    <method name="Click"><arg direction="in" type="u" name="id"/><arg direction="in" type="s" name="action"/></method>
  </interface>
</node>
"""

PATH = "/org/freedesktop/Notifications"
IFACE = "org.freedesktop.Notifications"


def main():
    record_file, work = sys.argv[1], os.path.realpath(sys.argv[2])
    address = os.environ.get("DBUS_SESSION_BUS_ADDRESS", "")
    if f"path={work}/" not in address:
        sys.exit("notification-server: not on the test's private bus; refusing to start")

    loop = GLib.MainLoop()
    connection = Gio.bus_get_sync(Gio.BusType.SESSION, None)
    node = Gio.DBusNodeInfo.new_for_xml(INTROSPECTION)
    state = {"next": 1}

    def plain(value):
        unpacked = value.unpack()
        return unpacked if isinstance(unpacked, (str, int, float, bool)) else f"<{value.get_type_string()}>"

    def emit(name, params):
        connection.emit_signal(None, PATH, IFACE, name, params)

    def on_call(_conn, sender, _path, interface, method, params, invocation):
        if interface == IFACE and method == "GetCapabilities":
            invocation.return_value(GLib.Variant("(as)", (["actions", "body"],)))
        elif interface == IFACE and method == "GetServerInformation":
            invocation.return_value(GLib.Variant("(ssss)", ("otomo-test", "otomo", "1", "1.2")))
        elif interface == IFACE and method == "Notify":
            app_name, replaces_id, icon, summary, body, actions, hints, timeout = params.unpack()
            nid = replaces_id or state["next"]
            state["next"] = max(state["next"], nid + 1)
            record = {
                "id": nid,
                "sender": sender,
                "appName": app_name,
                "replacesId": replaces_id,
                "summary": summary,
                "body": body,
                "actions": actions,
                "hints": {k: plain(params.get_child_value(6).lookup_value(k, None)) for k in hints},
            }
            with open(record_file, "a", encoding="utf-8") as f:
                f.write(json.dumps(record) + "\n")
            invocation.return_value(GLib.Variant("(u)", (nid,)))
        elif interface == IFACE and method == "CloseNotification":
            emit("NotificationClosed", GLib.Variant("(uu)", (params.unpack()[0], 3)))
            invocation.return_value(None)
        elif method == "Click":
            nid, action = params.unpack()
            emit("ActionInvoked", GLib.Variant("(us)", (nid, action)))
            emit("NotificationClosed", GLib.Variant("(uu)", (nid, 2)))
            invocation.return_value(None)
        else:
            invocation.return_dbus_error("org.freedesktop.DBus.Error.UnknownMethod", method)

    for interface in node.interfaces:
        connection.register_object(PATH, interface, on_call, None, None)

    def on_lost(*_):
        sys.stderr.write("notification-server: could not own org.freedesktop.Notifications\n")
        loop.quit()

    Gio.bus_own_name_on_connection(connection, IFACE, Gio.BusNameOwnerFlags.NONE, None, on_lost)
    signal_add(GLib.PRIORITY_DEFAULT, signal.SIGTERM, lambda: loop.quit() or False)
    loop.run()


if __name__ == "__main__":
    main()
