#!/usr/bin/env python3
"""Split a stress runner's CPUs into broker and client sets along physical cores.

Reads `lscpu -p=CPU,CORE,SOCKET` from stdin and prints `BROKER_CPUS=...`,
`CLIENT_CPUS=...` and `IDLE_CPUS=...` lines for `$GITHUB_ENV`. Every hardware
thread of a physical core lands on the same side, so the brokers and the client
under test never share a core through SMT siblings, whatever order the kernel
numbers them in. The client takes the highest-numbered physical cores; the
brokers get the rest. With `--client-threads-per-core 1` the client runs on one
thread of each of its cores and the siblings stay out of both sets: two client threads on
one core slow each other down, which the client's CPU time would count as work.
"""

import argparse
import sys

MIN_BROKER_CORES = 2


def parse_topology(text):
    """Map each physical core, as (socket, core), to its sorted CPU ids."""
    cores = {}
    for line in text.splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        fields = line.split(",")
        if len(fields) < 3 or not all(field.strip().isdigit() for field in fields[:3]):
            raise ValueError(f"unparseable lscpu line: {line!r}")
        cpu, core, socket = (int(field) for field in fields[:3])
        cores.setdefault((socket, core), []).append(cpu)
    if not cores:
        raise ValueError("lscpu reported no CPUs")
    return {key: sorted(cpus) for key, cpus in cores.items()}


def format_cpu_list(cpus):
    """Format CPU ids as a compact cpuset list, for example `0-5,8-13`."""
    ranges = []
    for cpu in sorted(cpus):
        if ranges and cpu == ranges[-1][1] + 1:
            ranges[-1][1] = cpu
        else:
            ranges.append([cpu, cpu])
    return ",".join(str(start) if start == end else f"{start}-{end}" for start, end in ranges)


def split_cpus(cores, client_cores, client_threads_per_core=None):
    """Return (broker_cpus, client_cpus, idle_cpus), giving the client the last physical cores.

    ``client_threads_per_core`` limits the client to that many hardware threads of each of
    its cores; the remaining siblings are idle. None gives the client every thread."""
    if client_cores < 1:
        raise ValueError("client needs at least one physical core")
    if client_threads_per_core is not None and client_threads_per_core < 1:
        raise ValueError("client needs at least one thread per core")
    ordered = sorted(cores.values(), key=lambda cpus: cpus[0])
    broker_core_count = len(ordered) - client_cores
    if broker_core_count < MIN_BROKER_CORES:
        raise ValueError(
            f"{len(ordered)} physical core(s) cannot give the client {client_cores} "
            f"and the brokers at least {MIN_BROKER_CORES}"
        )
    broker = [cpu for cpus in ordered[:broker_core_count] for cpu in cpus]
    limit = client_threads_per_core
    client = [cpu for cpus in ordered[broker_core_count:] for cpu in cpus[:limit]]
    idle = [] if limit is None else [cpu for cpus in ordered[broker_core_count:] for cpu in cpus[limit:]]
    return broker, client, idle


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client-cores", type=int, default=2, help="physical cores for the client")
    parser.add_argument("--client-threads-per-core", type=int,
                        help="hardware threads the client uses on each of its cores (default: all)")
    args = parser.parse_args(argv)
    try:
        cores = parse_topology(sys.stdin.read())
        broker, client, idle = split_cpus(cores, args.client_cores, args.client_threads_per_core)
    except ValueError as error:
        print(f"::error::{error}", file=sys.stderr)
        return 1
    print(f"BROKER_CPUS={format_cpu_list(broker)}")
    print(f"CLIENT_CPUS={format_cpu_list(client)}")
    print(f"IDLE_CPUS={format_cpu_list(idle)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
