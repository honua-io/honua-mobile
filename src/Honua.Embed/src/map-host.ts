import type { Map as MapLibre } from 'maplibre-gl';
import { MapHostBridge } from './map-host-bridge';

interface WindowsChannel extends EventTarget {
  postMessage(message: Record<string, unknown>): void;
}

interface StringChannel {
  postMessage(message: string): void;
}

interface MapWindow extends Window {
  chrome?: { webview?: WindowsChannel };
  honuaAndroid?: StringChannel;
  webkit?: { messageHandlers?: { honuaMap?: StringChannel } };
  honuaMapReceive?: (message: unknown) => void;
}

// Android WebView prepends InputStream.available() to the router's actual Content-Length.
// The stream estimate is a signed int and can be zero even for a large archive or a HEAD response.
function androidRoutedResponse(response: Response): Response {
  const length = response.headers.get('content-length')?.match(/^\d+,\s*(\d+)$/)?.[1];
  if (!length || !response.url) return response;
  const url = new URL(response.url);
  if (url.origin !== 'https://app.honua.local' || !/^\/(offline|proxy)\//.test(url.pathname)) return response;

  const originalHeaders = response.headers;
  const headers = new Headers(originalHeaders);
  headers.set('content-length', length);
  // Preserve the immutable header guard on network responses.
  headers.append = originalHeaders.append.bind(originalHeaders);
  headers.delete = originalHeaders.delete.bind(originalHeaders);
  headers.set = originalHeaders.set.bind(originalHeaders);
  const clone = response.clone.bind(response);
  Object.defineProperties(response, {
    headers: { value: headers },
    clone: { value: () => androidRoutedResponse(clone()) },
  });
  return response;
}

// Android WebView can report the correct WebGL dimensions after native layout while its
// original drawing buffer still presents transparent frames. Reallocate after the first
// frame at each new size, leaving MapLibre's camera, effective DPI and GL state intact.
function arrangeAndroidCanvas(map: MapLibre) {
  const canvas = map.getCanvas();
  const gl = canvas.getContext('webgl2');
  if (!gl) return;
  let frame = 0;
  let width = 0;
  let height = 0;
  const refresh = () => {
    frame = 0;
    if (!canvas.width || !canvas.height || gl.isContextLost() ||
        (canvas.width === width && canvas.height === height)) return;
    width = canvas.width;
    height = canvas.height;
    canvas.width = width === 1 ? 2 : 1;
    // Reading the drawing-buffer extent forces WebView to allocate the intermediate size.
    void gl.drawingBufferWidth;
    canvas.width = width;
    map.triggerRepaint();
  };
  const schedule = () => { if (!frame) frame = requestAnimationFrame(refresh); };
  map.once('render', schedule);
  map.on('resize', schedule);
  map.once('remove', () => cancelAnimationFrame(frame));
}

const ANDROID_HOST_ORIGIN = 'https://app.honua.local';

function isTrustedHostMessage(
  event: MessageEvent,
  host: MapWindow,
  windows: WindowsChannel | undefined,
): boolean {
  const origin = typeof event.origin === 'string' ? event.origin : '';
  if (origin === ANDROID_HOST_ORIGIN) {
    return true;
  }

  if (windows) {
    const expectedOrigin = host.location.origin;
    if (expectedOrigin !== '' && expectedOrigin !== 'null' && origin === expectedOrigin) {
      return true;
    }

    // Edge WebView2 dispatches host messages on chrome.webview with an empty/undefined
    // origin and event.source set to chrome.webview (or null in synthetic test harnesses).
    return origin === '' && (
      event.source === null
      || event.source === undefined
      || (event.source as unknown) === windows
    );
  }

  // Android WebView.postWebMessage delivers host-originated MessageEvents on window
  // with an empty origin ("") and null source; browser postMessage calls populate a
  // non-empty origin (including "null" for opaque/sandboxed frames).
  return origin === '' && event.source === null;
}

export function mountMapHost(host: MapWindow, container: HTMLElement) {
  if (host !== host.top) return;
  const windows = host.chrome?.webview;
  const android = host.honuaAndroid;
  const apple = host.webkit?.messageHandlers?.honuaMap;
  const applePage = host.location.protocol === 'honua-local:' && host.location.host === 'app';
  const native = host.location.origin === ANDROID_HOST_ORIGIN ? android : applePage ? apple : undefined;
  if (!windows && !native) return;

  const fetch = host.fetch;
  if (native && native === android) {
    host.fetch = (...args) => fetch.apply(host, args).then(androidRoutedResponse);
  }

  const bridge = new MapHostBridge(container, message => {
    if (windows) windows.postMessage(message);
    else native!.postMessage(JSON.stringify(message));
  }, native && native === android ? arrangeAndroidCanvas : undefined);
  const receive = (event: Event) => {
    const messageEvent = event as MessageEvent;
    if (!isTrustedHostMessage(messageEvent, host, windows)) return;
    bridge.receive(messageEvent.data);
  };
  const target = windows ?? (native === android ? host : undefined);
  target?.addEventListener('message', receive);
  if (!target) {
    host.honuaMapReceive = message => bridge.receive(message);
    host.dispatchEvent(new Event('honua-map-receiver-ready'));
  }
  host.addEventListener('pagehide', () => {
    if (native && native === android) host.fetch = fetch;
    target?.removeEventListener('message', receive);
    delete host.honuaMapReceive;
    bridge.dispose();
  }, { once: true });
}

const container = document.getElementById('map');
if (container) mountMapHost(window, container);
