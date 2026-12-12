/**
 * The scan's outcome of a file, as the live connection reports it (`FileReady`, `FileRejected`), handed to the upload
 * that waits for it. The live updates feed it; an upload listens for its own file. Nothing is kept: an event nobody
 * waits for is dropped, and the upload's slow poll covers one that was missed.
 */
export type FileOutcome = 'ready' | 'rejected';

const waiting = new Map<string, Set<(outcome: FileOutcome) => void>>();

/** Calls `listener` once with the outcome of the file; returns the function that stops listening. */
export function onFileOutcome(fileId: string, listener: (outcome: FileOutcome) => void): () => void {
  const listeners = waiting.get(fileId) ?? new Set();
  listeners.add(listener);
  waiting.set(fileId, listeners);
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0 && waiting.get(fileId) === listeners) waiting.delete(fileId);
  };
}

export function noteFileOutcome(fileId: string, outcome: FileOutcome): void {
  for (const listener of [...(waiting.get(fileId) ?? [])]) listener(outcome);
}
