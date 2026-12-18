set -e
cd ~/wt
if [ ! -d alloc-trace-micro-22891ae ]; then
  git clone -q /mnt/c/Users/tamas/source/repos/Outbox alloc-trace-micro-22891ae
fi
cd alloc-trace-micro-22891ae
git checkout -q --detach 22891ae
git log --oneline -1
ls
ls Princz.Outbox.Test | head -50
ls Princz.Outbox.Test/TestUtils
ls Princz.Outbox.Benchmark Princz.Outbox.Benchmark/Benchmarks Princz.Outbox.Benchmark/Benchmarks/Micro Princz.Outbox.Benchmark/Benchmarks/Outbox
