// LiveSet.BrowserStorage: cross-tab change notifications and IndexedDB access for local LiveSet tables.
// Rows cross the interop boundary as JSON text (an object of row name -> row), which .NET (de)serializes with the
// table's JsonTypeInfo, so the .NET side stays trimming- and AOT-safe.

const tabId = globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random()}`;

// localStorage: another tab's setItem/removeItem/clear raises "storage" here (never for this tab's own writes).
export function watchStorage(key, listener) {
  const handler = event => {
    if (event.storageArea === localStorage && (event.key === null || event.key === key)) {
      listener.invokeMethodAsync('OnChanged', null).catch(() => {});
    }
  };
  window.addEventListener('storage', handler);
  return { dispose: () => window.removeEventListener('storage', handler) };
}

// IndexedDB: one database per table, holding one "rows" store of row name -> the row's JSON text as .NET wrote it
// (never parsed here, so numbers beyond 2^53 keep every digit).
const databases = new Map();
const channels = new Map();

function open(name) {
  let database = databases.get(name);
  if (!database) {
    database = new Promise((resolve, reject) => {
      const request = indexedDB.open(name, 1);
      request.onupgradeneeded = () => {
        if (!request.result.objectStoreNames.contains('rows')) {
          request.result.createObjectStore('rows');
        }
      };
      request.onsuccess = () => {
        const db = request.result;
        // Another tab deleting or upgrading the database: let it, and reopen on next use.
        db.onversionchange = () => { db.close(); databases.delete(name); };
        db.onclose = () => databases.delete(name);
        resolve(db);
      };
      request.onerror = () => { databases.delete(name); reject(request.error); };
    });
    databases.set(name, database);
  }
  return database;
}

function completion(transaction) {
  return new Promise((resolve, reject) => {
    transaction.oncomplete = () => resolve();
    transaction.onerror = () => reject(transaction.error);
    transaction.onabort = () => reject(transaction.error ?? new DOMException('The transaction was aborted.', 'AbortError'));
  });
}

function result(request) {
  return new Promise((resolve, reject) => {
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
}

function channel(name) {
  let found = channels.get(name);
  if (!found) {
    found = new BroadcastChannel(`liveset:${name}`);
    channels.set(name, found);
  }
  return found;
}

export async function idbReadAll(name) {
  const store = (await open(name)).transaction('rows', 'readonly').objectStore('rows');
  const [keys, values] = await Promise.all([result(store.getAllKeys()), result(store.getAll())]);
  const rows = Object.create(null);
  keys.forEach((key, i) => {
    if (typeof key === 'string' && typeof values[i] === 'string') {
      rows[key] = values[i];
    }
  });
  return JSON.stringify(rows);
}

export async function idbRead(name, keys) {
  const store = (await open(name)).transaction('rows', 'readonly').objectStore('rows');
  const values = await Promise.all(keys.map(key => result(store.get(key))));
  const rows = Object.create(null);
  keys.forEach((key, i) => {
    if (typeof key === 'string' && typeof values[i] === 'string') {
      rows[key] = values[i];
    }
  });
  return JSON.stringify(rows);
}

// One readwrite transaction: all of it is stored, or none. Other tabs are told which rows changed.
export async function idbApply(name, putsJson, deletes, replace) {
  const puts = JSON.parse(putsJson);
  const transaction = (await open(name)).transaction('rows', 'readwrite');
  const store = transaction.objectStore('rows');
  if (replace) {
    store.clear();
  }
  for (const key of deletes) {
    store.delete(key);
  }
  for (const key of Object.keys(puts)) {
    store.put(puts[key], key);
  }
  await completion(transaction);
  // The write has landed: a failed notification (no BroadcastChannel, a closed channel) must not fail it.
  try {
    channel(name).postMessage({ tabId, keys: replace ? null : [...Object.keys(puts), ...deletes] });
  } catch (error) {
    console.warn('LiveSet: could not notify other tabs of an IndexedDB write.', error);
  }
}

export function idbWatch(name, listener) {
  const handler = event => {
    const message = event.data;
    if (message && message.tabId !== tabId) {
      listener.invokeMethodAsync('OnChanged', message.keys ? JSON.stringify(message.keys) : null).catch(() => {});
    }
  };
  const found = channel(name);
  found.addEventListener('message', handler);
  return { dispose: () => found.removeEventListener('message', handler) };
}
