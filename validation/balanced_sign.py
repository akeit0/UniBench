"""Independent reference: cross every possible slot pattern weight with both order counts."""
from functools import cache
from math import comb


@cache
def tails(n):
    weights = {n // 2, (n + 1) // 2}
    total = sum(comb(n, w) for w in weights)
    worst = [0] * (n + 1)
    for pattern in range(n + 1):
        distances = [0] * (n + 1)
        for w in weights:
            for overlap in range(max(0, w - (n - pattern)), min(w, pattern) + 1):
                d = pattern + w - 2 * overlap
                distances[d] += comb(pattern, overlap) * comb(n - pattern, w - overlap)
        tail = 0
        for d, count in enumerate(distances):
            tail += count
            worst[d] = max(worst[d], tail)
    return worst, total
