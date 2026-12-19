// Copyright 2026 克里斯提亚娜
//! Final non-directional lightmaps only. Keep high-sample geometry detail
//! where the full-frame lightmap filter would otherwise cross a shadow edge.
use crate::Glim;
use glam::{Vec3, Vec4};
use rayon::prelude::*;

/// Opt in per bake, without changing the layout of the shared GlimConfig.
/// # Safety
/// `app` must be the live, exclusively owned app before rendering begins.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_enable_finish(app: *mut Glim) {
    if let Some(app) = unsafe { app.as_mut() } {
        app.finish = !app.config.is_preview;
    }
}

fn smooth(t: f32) -> f32 {
    let x = t.clamp(0.0, 1.0);
    x * x * (3.0 - 2.0 * x)
}

// Read only the original atlas. Reuse the OIDN output for the result so a
// 4096² bake needs no additional full-size allocations. Never use padding
// (zero coverage) as evidence that neighboring light belongs to the chart.
pub fn preserve_detail(raw: &[Vec4], filtered: &mut [Vec4], width: usize) {
    let height = filtered.len() / width;
    filtered
        .par_chunks_mut(width)
        .enumerate()
        .for_each(|(y, row)| {
            for (x, dst) in row.iter_mut().enumerate() {
                let sample = raw[y * width + x];
                if sample.w <= 0.0 {
                    continue;
                }
                let p = sample.truncate();
                let mut lo = Vec3::splat(f32::MAX);
                let mut hi = Vec3::splat(f32::MIN);
                let mut sum = Vec3::ZERO;
                let mut count = 0;
                for j in y.saturating_sub(1)..=(y + 1).min(height - 1) {
                    for i in x.saturating_sub(1)..=(x + 1).min(width - 1) {
                        let v = raw[j * width + i];
                        if (x == i && y == j) || v.w <= 0.0 {
                            continue;
                        }
                        let c = v.truncate();
                        lo = lo.min(c);
                        hi = hi.max(c);
                        sum += c;
                        count += 1;
                    }
                }
                if count < 4 || sample.w < 0.5 {
                    *dst = sample;
                    continue;
                }
                let clean = dst.truncate().max(Vec3::ZERO);
                let mean = sum / count as f32;
                let scale = mean.max_element().max(0.0) + 0.01;
                let contrast = (hi - lo).max_element() / scale;
                // A very bright singleton, unsupported by neighbors and OIDN,
                // should not be restored as a sharp detail on an otherwise flat wall.
                let excess = (p - hi.max(clean)).max_element() / scale;
                let isolated = smooth((excess - 0.25) / 0.75) * (1.0 - smooth(contrast / 0.18));
                let edge = smooth((contrast - 0.065) / 0.125);
                // Keep the hue of a smooth patch close to its local measurement.
                // Increase trust in the raw sample near fine boundaries, including
                // equal-luminance edges between surfaces of different colors.
                if edge >= 1.0 {
                    *dst = sample;
                    continue;
                }
                // Only widen the footprint on a quiet patch. Suppress contributions
                // from the other side of a shadow, UV gap or color boundary.
                let mut total = 0.0;
                let mut local = Vec3::ZERO;
                // Widen the binomial kernel only on very flat patches. Both
                // kernels are symmetric and reject alternating grain.
                let quiet = 1.0 - smooth((contrast - 0.018) / 0.024);
                let radius = if quiet > 0.0 { 3 } else { 2 };
                let proximity = [
                    1.0,
                    (2.0 + quiet * 0.5) / 3.0,
                    (1.0 + quiet * 1.85) / 6.0,
                    0.15 * quiet,
                ];
                for j in y.saturating_sub(radius)..=(y + radius).min(height - 1) {
                    for i in x.saturating_sub(radius)..=(x + radius).min(width - 1) {
                        let v = raw[j * width + i];
                        if v.w <= 0.0 {
                            continue;
                        }
                        let delta = (v.truncate() - mean).abs().max_element() / scale;
                        let w = proximity[x.abs_diff(i)]
                            * proximity[y.abs_diff(j)]
                            * (1.0 - smooth((delta - 0.03) / 0.065));
                        local += v.truncate() * w;
                        total += w;
                    }
                }
                let anchor = if total > 0.0 { local / total } else { clean };
                // Keep the local radiance when the denoiser leaked in light
                // from another chart. Do not mix in its low-frequency bias.
                let leak = smooth(((clean - anchor).abs().max_element() / scale - 0.015) / 0.055);
                let flat = anchor.lerp(clean, (0.13 - 0.09 * quiet) * (1.0 - leak));
                *dst = flat.lerp(p, edge).lerp(clean, isolated).extend(sample.w);
            }
        });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finish_preserves_chromatic_edges_and_coverage() {
        let mut raw = [Vec4::new(0.7, 0.1, 0.1, 1.0); 25];
        for row in raw.chunks_mut(5) {
            row[3..].fill(Vec4::new(0.1, 0.28, 0.1, 1.0));
        }
        raw[6].w = 0.2;
        let mut out = [Vec4::splat(0.3); 25];
        preserve_detail(&raw, &mut out, 5);
        assert_eq!(out[12], raw[12]);
        assert_eq!(out[13], raw[13]);
        assert_eq!(out[6], raw[6]);
    }

    #[test]
    fn quiet_dark_patch_rejects_bleed_and_reduces_grain() {
        let mut raw = [Vec4::new(0.081, 0.081, 0.081, 1.0); 81];
        for i in (0..81).step_by(2) {
            raw[i] = Vec4::new(0.079, 0.079, 0.079, 1.0);
        }
        let mut out = [Vec4::new(0.5, 0.8, 0.1, 1.0); 81];
        preserve_detail(&raw, &mut out, 9);
        for &i in &[40, 41] {
            assert!((out[i].truncate() - Vec3::splat(0.08)).abs().max_element() < 0.00003);
        }
    }

    #[test]
    fn finish_suppresses_spike_and_ignores_padding() {
        let mut raw = [Vec4::ONE; 25];
        raw[12].x = 3000.0;
        raw[6] = Vec4::new(45.0, 0.0, 1.0, 0.0);
        let mut out = [Vec4::ONE; 25];
        preserve_detail(&raw, &mut out, 5);
        assert_eq!(out[12], Vec4::ONE);
        raw[12].x = 1.018;
        preserve_detail(&raw, &mut out, 5);
        assert!(out[12].x > 1.0 && out[12].x < 1.004);
    }
}
