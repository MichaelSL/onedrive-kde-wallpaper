// SPDX-License-Identifier: GPL-2.0-or-later

import QtQuick
import QtQuick.Controls as QQC2

import org.kde.kirigami as Kirigami

Kirigami.FormLayout {
    id: root

    property int cfg_IntervalMinutes
    property int cfg_FillMode
    property alias cfg_ShowCaption: showCaptionCheckBox.checked
    property alias cfg_ServicePort: servicePortSpinBox.value
    property string cfg_SlotId

    // Filled from GET /status; null while unknown or when the service is unreachable.
    property var serviceStatus: null
    property bool serviceReachable: false
    readonly property int excludedCount: root.serviceStatus ? root.serviceStatus.excludedCount : 0

    onCfg_IntervalMinutesChanged: intervalComboBox.currentIndex = intervalComboBox.indexOfValue(root.cfg_IntervalMinutes)
    onCfg_FillModeChanged: fillModeComboBox.currentIndex = fillModeComboBox.indexOfValue(root.cfg_FillMode)
    onCfg_ServicePortChanged: Qt.callLater(root.refreshStatus)
    Component.onCompleted: root.refreshStatus()

    function request(method, path, onDone) {
        const xhr = new XMLHttpRequest();
        xhr.onreadystatechange = () => {
            if (xhr.readyState === XMLHttpRequest.DONE) {
                onDone(xhr.status, xhr.responseText);
            }
        };
        xhr.open(method, "http://127.0.0.1:" + root.cfg_ServicePort + path);
        if (method !== "GET") {
            xhr.setRequestHeader("X-OneDrive-Wallpaper", "1");
        }
        xhr.send();
    }

    function refreshStatus() {
        root.request("GET", "/status", (status, body) => {
            if (status !== 200) {
                root.serviceReachable = false;
                root.serviceStatus = null;
                return;
            }
            try {
                root.serviceStatus = JSON.parse(body);
                root.serviceReachable = true;
            } catch (e) {
                root.serviceReachable = false;
                root.serviceStatus = null;
            }
        });
    }

    // RFC 4122 version 4 UUID (same format main.qml generates).
    function generateUuid() {
        return "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx".replace(/[xy]/g, c => {
            const r = Math.floor(Math.random() * 16);
            const v = c === "x" ? r : (r & 0x3) | 0x8;
            return v.toString(16);
        });
    }

    function formatCount(n) {
        return Number(n).toLocaleString(Qt.locale(), "f", 0);
    }

    function statusText() {
        if (!root.serviceReachable || !root.serviceStatus) {
            return i18n("Service not reachable on port %1. Start it with: systemctl --user start onedrive-wallpaper — or, if you changed `port`, restart it: systemctl --user restart onedrive-wallpaper", root.cfg_ServicePort);
        }
        const s = root.serviceStatus;
        const text = root.authText(s);
        if (s.restartRequired) {
            return text + "\n" + i18n("Restart required: systemctl --user restart onedrive-wallpaper");
        }
        return text;
    }

    function authText(s) {
        switch (s.authState) {
        case "SignedIn":
            if (s.indexing) {
                return i18n("Signed in · Indexing… %1 photos so far · %2 eligible", root.formatCount(s.indexedCount), root.formatCount(s.eligibleCount));
            }
            return i18n("Signed in · %1 photos indexed · %2 eligible", root.formatCount(s.indexedCount), root.formatCount(s.eligibleCount));
        case "KeyringLocked":
            return i18n("Keyring locked — unlock your desktop keyring");
        default:
            return i18n("Not signed in — run onedrive-wallpaper login");
        }
    }

    QQC2.ComboBox {
        id: intervalComboBox
        Kirigami.FormData.label: i18n("Change photo every:")
        textRole: "text"
        valueRole: "value"
        model: [
            {
                "text": i18n("15 minutes"),
                "value": 15
            },
            {
                "text": i18n("1 hour"),
                "value": 60
            },
            {
                "text": i18n("6 hours"),
                "value": 360
            },
            {
                "text": i18n("1 day"),
                "value": 1440
            }
        ]
        Component.onCompleted: currentIndex = indexOfValue(root.cfg_IntervalMinutes)
        onActivated: root.cfg_IntervalMinutes = currentValue
    }

    QQC2.ComboBox {
        id: fillModeComboBox
        Kirigami.FormData.label: i18n("Positioning:")
        textRole: "text"
        valueRole: "value"
        model: [
            {
                "text": i18n("Scaled and cropped"),
                "value": 0
            },
            {
                "text": i18n("Fit with blurred background"),
                "value": 1
            }
        ]
        Component.onCompleted: currentIndex = indexOfValue(root.cfg_FillMode)
        onActivated: root.cfg_FillMode = currentValue
    }

    QQC2.CheckBox {
        id: showCaptionCheckBox
        Kirigami.FormData.label: i18n("Caption:")
        text: i18n("Show date caption")
    }

    QQC2.SpinBox {
        id: servicePortSpinBox
        Kirigami.FormData.label: i18n("Service port:")
        from: 1024
        to: 65535
        editable: true
        textFromValue: (value, locale) => String(value)
        valueFromText: (text, locale) => parseInt(text, 10)
    }

    Kirigami.Separator {
        Kirigami.FormData.isSection: true
    }

    QQC2.Label {
        Kirigami.FormData.label: i18n("Status:")
        text: root.statusText()
        wrapMode: Text.Wrap
        textFormat: Text.PlainText
    }

    QQC2.Button {
        text: i18n("Reset excluded photos (%1)", root.formatCount(root.excludedCount))
        icon.name: "edit-undo"
        enabled: root.serviceReachable && root.excludedCount > 0
        onClicked: root.request("POST", "/excluded/reset", () => root.refreshStatus())
    }

    QQC2.Button {
        Kirigami.FormData.label: i18n("Screen slot:")
        text: i18n("Use a new slot for this screen")
        icon.name: "view-refresh"
        // Takes effect on Apply; the old slot is forgotten by the service after 7 days.
        onClicked: root.cfg_SlotId = root.generateUuid()
    }

    QQC2.Label {
        text: i18n("Use this if two screens always show the same photo (their settings share one slot).")
        wrapMode: Text.Wrap
        textFormat: Text.PlainText
        font: Kirigami.Theme.smallFont
    }

    // Keep the counts moving while the service indexes.
    Timer {
        interval: 5000
        repeat: true
        running: root.serviceReachable && root.serviceStatus !== null && root.serviceStatus.indexing
        onTriggered: root.refreshStatus()
    }
}
