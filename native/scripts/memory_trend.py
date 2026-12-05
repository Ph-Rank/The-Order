"""Describe mature memory trends without confusing a small absolute delta with a plateau.

This detector is evidence about a time series, not proof of an allocation owner.
Window medians reduce GC sawtooth noise; within-window MAD and regression residuals
both contribute to uncertainty. Three standard errors, monotonicity, and an endpoint
signal must agree before classifying sustained growth. No candidate-derived growth
allowance is used. An incomplete recording cannot pass as stable.
"""
import math
import statistics


def memory_trend(samples, *, time_key="elapsedMs", time_scale=.001,
                 field="privateBytes", warmup_seconds=900, window_seconds=900,
                 minimum_windows=5, resolution=4096):
    points = [(s[time_key] * time_scale, s[field]) for s in samples]
    if not points or any(not math.isfinite(t) or not math.isfinite(v) for t, v in points):
        raise ValueError("Finite nonempty resource samples required")
    if any(b[0] <= a[0] for a, b in zip(points, points[1:])):
        raise ValueError("Strictly increasing sample clock required")
    windows = []
    last = points[-1][0]
    start = warmup_seconds
    while start + window_seconds <= last + window_seconds * .05:
        part = [(t, v) for t, v in points if start <= t < start + window_seconds]
        # Require coverage, rather than allowing a few stale samples to stand for a window.
        if len(part) >= 8 and part[-1][0] - part[0][0] >= window_seconds * .8:
            median = statistics.median(v for _, v in part)
            mad = statistics.median(abs(v - median) for _, v in part)
            windows.append(dict(startSeconds=start, samples=len(part), median=median,
                                medianNoise=max(resolution, 1.4826 * mad / math.sqrt(len(part)))))
        start += window_seconds
    result = dict(field=field, warmupSeconds=warmup_seconds, windowSeconds=window_seconds,
                  windows=windows, minimumWindows=minimum_windows,
                  classification="INSUFFICIENT_EVIDENCE", sustainedGrowth=None)
    if len(windows) < minimum_windows:
        return result
    x = [(w["startSeconds"] + window_seconds / 2) / 3600 for w in windows]
    y = [w["median"] for w in windows]
    xm, ym = statistics.mean(x), statistics.mean(y)
    ssx = sum((t - xm)**2 for t in x)
    slope = sum((t - xm) * (v - ym) for t, v in zip(x, y)) / ssx
    residual = sum((v - ym - slope * (t - xm))**2 for t, v in zip(x, y))
    variance = sum((v - ym)**2 for v in y)
    residual_se = math.sqrt(residual / (len(x) - 2) / ssx)
    median_se = math.sqrt(sum(w["medianNoise"]**2 * (t - xm)**2
                              for t, w in zip(x, windows))) / ssx
    standard_error = max(residual_se, median_se)
    comparisons = [b - a for i, a in enumerate(y) for b in y[i + 1:]]
    monotonicity = sum(d > 0 for d in comparisons) / len(comparisons)
    gain = statistics.mean(y[-2:]) - statistics.mean(y[:2])
    gain_noise = math.sqrt(sum(w["medianNoise"]**2 for w in windows[:2] + windows[-2:])) / 2
    sustained = slope - 3 * standard_error > 0 and monotonicity >= .8 and gain > 3 * gain_noise
    result.update(classification="SUSTAINED_GROWTH" if sustained else "NO_SUSTAINED_GROWTH_DETECTED",
                  sustainedGrowth=sustained, slopePerHour=slope, slopeStandardError=standard_error,
                  slopeLowerThreeSE=slope - 3 * standard_error,
                  rSquared=1 - residual / variance if variance else 1,
                  positivePairFraction=monotonicity, endpointGain=gain, endpointNoise=gain_noise,
                  lateWindowRange=max(y[-3:]) - min(y[-3:]),
                  note="Absence of a detected trend does not establish an owner or prove an overnight plateau.")
    return result
