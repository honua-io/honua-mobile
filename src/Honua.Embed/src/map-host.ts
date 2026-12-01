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

export function mountMapHost(host: MapWindow, container: HTMLElement) {
  if (host !== host.top) return;
  const windows = host.chrome?.webview;
  const android = host.honuaAndroid;
  const apple = host.webkit?.messageHandlers?.honuaMap;
  const applePage = host.location.protocol === 'honua-local:' && host.location.host === 'app';
  const native = host.location.origin === 'https://app.honua.local' ? android : applePage ? apple : undefined;
  if (!windows && !native) return;

  const bridge = new MapHostBridge(container, message => {
    if (windows) windows.postMessage(message);
    else native!.postMessage(JSON.stringify(message));
  });
  const receive = (event: Event) => bridge.receive((event as MessageEvent).data);
  const target = windows ?? (native === android ? host : undefined);
  target?.addEventListener('message', receive);
  if (!target) host.honuaMapReceive = message => bridge.receive(message);
  host.addEventListener('pagehide', () => {
    target?.removeEventListener('message', receive);
    delete host.honuaMapReceive;
    bridge.dispose();
  }, { once: true });
}

const container = document.getElementById('map');
if (container) mountMapHost(window, container);
