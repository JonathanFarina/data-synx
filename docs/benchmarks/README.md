# Benchmarks

Performance evidence for PLAN items and the budgets in GUARDRAILS §G4.

Run all benchmarks:

```bash
dotnet run -c Release --project tests/DataSynx.Benchmarks -- --filter '*'
```

Each study records the machine it ran on. Cloud CI machines are much slower than Apple Silicon, so the CI budget (G4.3: ≥ 500 MB/s) is lower than the Apple Silicon target (≥ 1 GB/s).

| Study | Item |
|---|---|
| [F-1.1-chunker.md](F-1.1-chunker.md) | FastCDC throughput, edit locality, choice of chunk sizes |
| [F-1.2-blake3.md](F-1.2-blake3.md) | BLAKE3 correctness and throughput |
| [F-1.3-compression.md](F-1.3-compression.md) | zstd rules, real-format samples, throughput |
| [F-1.4-crypto.md](F-1.4-crypto.md) | Crypto vectors (NIST, RFC, Wycheproof), API guard rails, cost |
