"""Read a single finished session. Never starts a process or sends window messages."""
import argparse
import csv
import math
from collections import defaultdict
from pathlib import Path

def summarize(path):
    bins = defaultdict(list)
    seen = set()
    with path.open(encoding='utf-8-sig', newline='') as stream:
        for row in csv.DictReader(stream):
            sequence = int(row['sequence'])
            if sequence in seen or sequence <= 0:
                raise ValueError('Duplicate sequence or merged sessions')
            seen.add(sequence)
            ms = float(row['total_reveal_ms'])
            hits, total = int(row['sync_bank_hits']), int(row['items'])
            source, switch, expired = row['source'], row['hot_switch'], row['budget_expired']
            if (not math.isfinite(ms) or ms < 0 or not 0 <= hits <= total or source not in ('hover', 'click', 'other')
                    or switch not in ('0', '1') or expired not in ('0', '1')):
                raise ValueError(f'Invalid row {sequence}')
            bins[source, switch, 'warm' if hits == total else 'miss'].append((ms, int(expired)))
    if not bins:
        raise ValueError('No completed popup reveals')
    result = []
    for key, pairs in sorted(bins.items()):
        times = sorted(t for t, _ in pairs)
        n = len(times)
        def q(p):
            return times[math.ceil(n*p)-1]
        result.append((*key, n, q(.50), q(.95), sum(expired for _, expired in pairs)))
    return result

if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('session', type=Path)
    args = parser.parse_args()
    print('source,switch,cache,n,p50_ms,p95_ms,budget_expired_count')
    for values in summarize(args.session):
        print(*values, sep=',')
