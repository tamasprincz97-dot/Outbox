#!/bin/bash
# Inspects the PostgreSQL container's /dev/shm and the settings that use dynamic shared memory.
docker ps -a --format '{{.Names}} {{.Status}}'
docker start outbox-comparisons-pg
sleep 5
docker inspect outbox-comparisons-pg --format 'ShmSize={{.HostConfig.ShmSize}} Cmd={{.Config.Cmd}}'
docker exec outbox-comparisons-pg df -h /dev/shm
docker exec outbox-comparisons-pg ls -la /dev/shm
docker exec outbox-comparisons-pg psql -U postgres -At -c "select name||'='||setting from pg_settings where name in ('max_parallel_workers_per_gather','max_parallel_workers','dynamic_shared_memory_type','shared_buffers','work_mem','min_dynamic_shared_memory','shared_preload_libraries','max_connections','hash_mem_multiplier','jit')"
docker exec outbox-comparisons-pg psql -U postgres -At -c "select count(*) from pg_database"
docker exec outbox-comparisons-pg psql -U postgres -At -c "select name, allocated_size from pg_shmem_allocations order by allocated_size desc limit 8"
