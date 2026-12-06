// SPDX-License-Identifier: GPL-2.0-or-later

import QtQuick
import QtQuick.Effects

import org.kde.kirigami as Kirigami
import org.kde.plasma.core as PlasmaCore
import org.kde.plasma.plasmoid

WallpaperItem {
    id: root

    readonly property string slotId: root.configuration.SlotId || ""
    readonly property int servicePort: root.configuration.ServicePort
    readonly property int intervalMinutes: root.configuration.IntervalMinutes
    readonly property int fillMode: root.configuration.FillMode
    readonly property bool showCaption: root.configuration.ShowCaption
    readonly property string baseUrl: "http://127.0.0.1:" + root.servicePort

    readonly property real devicePixelRatio: Screen.devicePixelRatio > 0 ? Screen.devicePixelRatio : 1
    readonly property int requestWidth: Math.round(root.width * root.devicePixelRatio)
    readonly property int requestHeight: Math.round(root.height * root.devicePixelRatio)

    // Photo currently on screen (null when nothing is shown).
    property var currentPhotoId: null
    property string currentCaption: ""
    property string shownUrl: ""

    // Photo being loaded into the hidden layer.
    property var loadingPhotoId: null
    property string loadingCaption: ""
    property string loadingUrl: ""
    property Item frontLayer: null
    property Item pendingLayer: null

    property bool pollInFlight: false
    property bool pollQueued: false

    // Any change here re-polls immediately (config change or screen resize).
    readonly property string pollKey: [root.slotId, root.servicePort, root.intervalMinutes, root.requestWidth, root.requestHeight].join("|")
    onPollKeyChanged: Qt.callLater(root.poll)

    contextualActions: [
        PlasmaCore.Action {
            text: i18n("Next photo")
            icon.name: "go-next"
            onTriggered: root.nextPhoto()
        },
        PlasmaCore.Action {
            text: i18n("Never show this photo again")
            icon.name: "edit-delete"
            enabled: root.currentPhotoId !== null
            onTriggered: root.excludeCurrentPhoto()
        }
    ]

    Component.onCompleted: {
        root.ensureSlotId();
        root.poll();
    }

    // The settings page can clear or replace the slot id ("Use a new slot for this screen").
    onSlotIdChanged: Qt.callLater(root.ensureSlotId)

    function isValidSlotId(id) {
        return /^[A-Za-z0-9-]{1,64}$/.test(id);
    }

    // RFC 4122 version 4 UUID.
    function generateUuid() {
        return "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx".replace(/[xy]/g, c => {
            const r = Math.floor(Math.random() * 16);
            const v = c === "x" ? r : (r & 0x3) | 0x8;
            return v.toString(16);
        });
    }

    function ensureSlotId() {
        if (!root.isValidSlotId(root.slotId)) {
            root.configuration.SlotId = root.generateUuid();
            root.configuration.writeConfig();
        }
    }

    // Sends a request to the local service; onDone(status, responseText) gets status 0 on network error or timeout.
    function request(method, path, onDone, timeoutMs) {
        const xhr = new XMLHttpRequest();
        let finished = false;
        const timeout = timeoutComponent.createObject(root, {
            "interval": timeoutMs || 10000
        });
        const finish = (status, body) => {
            if (finished) {
                return;
            }
            finished = true;
            timeout.destroy();
            onDone(status, body);
        };
        timeout.triggered.connect(() => {
            finish(0, "");
            xhr.abort();
        });
        xhr.onreadystatechange = () => {
            if (xhr.readyState === XMLHttpRequest.DONE) {
                finish(xhr.status, xhr.responseText);
            }
        };
        xhr.open(method, root.baseUrl + path);
        if (method !== "GET") {
            xhr.setRequestHeader("X-OneDrive-Wallpaper", "1");
        }
        xhr.send();
    }

    function poll() {
        if (!root.isValidSlotId(root.slotId) || root.requestWidth <= 0 || root.requestHeight <= 0) {
            return;
        }
        if (root.pollInFlight) {
            root.pollQueued = true;
            return;
        }
        root.pollInFlight = true;
        const path = "/slot/" + root.slotId + "/current?w=" + root.requestWidth + "&h=" + root.requestHeight + "&interval=" + root.intervalMinutes;
        // A rotation may download a photo; the service keeps going if we give up, so wait generously.
        root.request("GET", path, (status, body) => {
            if (status === 200) {
                root.applySlotView(body);
            }
            // Errors and non-200 responses keep the current image.
            root.pollInFlight = false;
            if (root.pollQueued) {
                root.pollQueued = false;
                Qt.callLater(root.poll);
            }
        }, 60000);
    }

    function applySlotView(body) {
        let view;
        try {
            view = JSON.parse(body);
        } catch (e) {
            return;
        }
        if (!view) {
            return;
        }
        if (view.photoId === null || view.photoId === undefined) {
            // While indexing keep whatever is shown; otherwise there is nothing to show (e.g. photo just excluded).
            if (view.state !== "indexing") {
                root.hideImage();
            }
            return;
        }
        if (!view.imageUrl) {
            // A photo without a servable rendition (offline, nothing cached): keep what is shown.
            return;
        }
        const url = root.baseUrl + view.imageUrl;
        const caption = view.caption || "";
        if (url === root.shownUrl) {
            root.currentCaption = caption;
            return;
        }
        if (url === root.loadingUrl) {
            root.loadingCaption = caption;
            return;
        }
        root.loadImage(url, view.photoId, caption);
    }

    function loadImage(url, photoId, caption) {
        if (fadeIn.running) {
            fadeIn.complete();
            root.finishFade();
        }
        const back = root.frontLayer === layerA ? layerB : layerA;
        if (root.pendingLayer && root.pendingLayer !== back) {
            root.pendingLayer.source = "";
        }
        root.loadingUrl = url;
        root.loadingPhotoId = photoId;
        root.loadingCaption = caption;
        root.pendingLayer = back;
        back.opacity = 0;
        back.z = 1;
        if (root.frontLayer) {
            root.frontLayer.z = 0;
        }
        back.source = url;
        root.handleLayerStatus(back);
    }

    function handleLayerStatus(item) {
        if (item !== root.pendingLayer) {
            return;
        }
        if (item.status === Image.Ready) {
            root.pendingLayer = null;
            root.currentPhotoId = root.loadingPhotoId;
            root.currentCaption = root.loadingCaption;
            root.shownUrl = root.loadingUrl;
            root.loadingUrl = "";
            root.loadingPhotoId = null;
            fadeIn.target = item;
            fadeIn.start();
        } else if (item.status === Image.Error) {
            // Keep the current image; the next poll retries.
            root.pendingLayer = null;
            root.loadingUrl = "";
            root.loadingPhotoId = null;
            item.source = "";
        }
    }

    function finishFade() {
        const incoming = fadeIn.target;
        if (!incoming) {
            return;
        }
        if (root.frontLayer && root.frontLayer !== incoming) {
            root.frontLayer.opacity = 0;
            root.frontLayer.source = "";
        }
        root.frontLayer = incoming;
        fadeIn.target = null;
    }

    function hideImage() {
        fadeIn.stop();
        fadeIn.target = null;
        for (const item of [layerA, layerB]) {
            item.opacity = 0;
            item.source = "";
        }
        root.frontLayer = null;
        root.pendingLayer = null;
        root.currentPhotoId = null;
        root.currentCaption = "";
        root.shownUrl = "";
        root.loadingUrl = "";
        root.loadingPhotoId = null;
    }

    function nextPhoto() {
        if (!root.isValidSlotId(root.slotId)) {
            return;
        }
        root.request("POST", "/slot/" + root.slotId + "/next", () => root.poll());
    }

    function excludeCurrentPhoto() {
        if (root.currentPhotoId === null) {
            return;
        }
        // Re-poll whatever the outcome: the service records the exclusion at once and stops serving the photo, even
        // when the rotation behind this request is still running (or the request timed out).
        root.request("POST", "/photo/" + root.currentPhotoId + "/exclude", () => root.poll());
    }

    component PhotoLayer: Item {
        id: photoLayer

        property url source
        property int fillMode: 0
        readonly property int status: foreground.status

        opacity: 0
        clip: true

        Image {
            id: blurSource
            anchors.fill: parent
            visible: false
            source: photoLayer.fillMode === 1 ? photoLayer.source : ""
            fillMode: Image.PreserveAspectCrop
            asynchronous: true
            cache: false
            autoTransform: true
        }

        MultiEffect {
            anchors.fill: parent
            visible: photoLayer.fillMode === 1
            source: blurSource
            autoPaddingEnabled: false
            blurEnabled: true
            blur: 1.0
            blurMax: 64
        }

        Image {
            id: foreground
            anchors.fill: parent
            source: photoLayer.source
            fillMode: photoLayer.fillMode === 1 ? Image.PreserveAspectFit : Image.PreserveAspectCrop
            asynchronous: true
            cache: false
            autoTransform: true
            smooth: true
        }
    }

    Rectangle {
        anchors.fill: parent
        color: "black"
    }

    PhotoLayer {
        id: layerA
        anchors.fill: parent
        fillMode: root.fillMode
        onStatusChanged: root.handleLayerStatus(layerA)
    }

    PhotoLayer {
        id: layerB
        anchors.fill: parent
        fillMode: root.fillMode
        onStatusChanged: root.handleLayerStatus(layerB)
    }

    NumberAnimation {
        id: fadeIn
        property: "opacity"
        from: 0
        to: 1
        duration: 1000
        easing.type: Easing.InOutQuad
        onFinished: root.finishFade()
    }

    Text {
        anchors.right: parent.right
        anchors.bottom: parent.bottom
        anchors.margins: Kirigami.Units.largeSpacing * 2
        z: 2
        visible: root.showCaption && root.currentCaption.length > 0
        text: root.currentCaption
        color: "white"
        font: Kirigami.Theme.defaultFont
        textFormat: Text.PlainText
        layer.enabled: true
        layer.effect: MultiEffect {
            shadowEnabled: true
            shadowColor: "black"
            shadowBlur: 0.3
            shadowHorizontalOffset: 1
            shadowVerticalOffset: 1
        }
    }

    Timer {
        interval: 15000
        running: true
        repeat: true
        onTriggered: root.poll()
    }

    Component {
        id: timeoutComponent
        Timer {
            interval: 10000
            running: true
        }
    }
}
