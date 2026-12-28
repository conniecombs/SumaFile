export function transferFixture() {
  const rows = [];
  for (let Round = 1; Round <= 7; Round++) {
    for (const Route of ['ordinary', 'verified', 'background', 'stalled']) {
      for (const Bytes of [4096, 64 * 1024 ** 2]) {
        rows.push({
          Round, Route, Bytes, Operation: (rows.length + 1).toString(16).padStart(32, '0'),
          VerifyContents: Route !== 'ordinary', FlushOnClose: Route !== 'ordinary',
          Sha256: Bytes === 4096 ? 'C'.repeat(64) : 'D'.repeat(64),
          PrepareMs: 5, PublishMs: 10 * Round * (Route === 'stalled' ? 2 : 1),
          FinishMs: 6, WorkerCpuMs: 8, WorkingSetBytes: 4096, HandlesBefore: 16, HandlesAfter: 19,
          UnreadBytes: Route === 'stalled' ? 8192 : 0,
        });
      }
    }
  }
  return { format: 2, engine: 'A'.repeat(64), service: 'B'.repeat(64), rows };
}
