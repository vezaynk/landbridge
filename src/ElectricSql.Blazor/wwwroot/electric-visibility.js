// Reports document visibility changes to .NET. Used by ElectricSql.Blazor's BrowserVisibility.
const listeners = new Map();
let nextId = 1;

export function subscribe(dotnetRef) {
  const id = nextId++;
  const handler = () => dotnetRef.invokeMethodAsync('OnVisibilityChanged', document.visibilityState === 'hidden');
  listeners.set(id, handler);
  document.addEventListener('visibilitychange', handler);
  return { id, hidden: document.visibilityState === 'hidden' };
}

export function unsubscribe(id) {
  const handler = listeners.get(id);
  if (handler) {
    document.removeEventListener('visibilitychange', handler);
    listeners.delete(id);
  }
}
