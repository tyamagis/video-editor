// パーティクルの決定的モデル（段階D・D1）。
// 状態を持たない純粋関数：パーティクル番号 n の粒子は、発生時刻・初速・大きさ・
// 寿命がシードと n だけから決定的に決まり、位置は経過時間の解析式で求まる。
// そのため「クリップ開始からのフレーム数」だけで全粒子の状態が再計算でき、
// 同じフレームを何度・どの順序で描いても同一結果になる（シーク耐性）。
// 逐次シミュレーションの積み上げには一切依存しない。

namespace Editor.Core;

/// <summary>ある時刻におけるパーティクル1粒の確定状態。座標は描画側の中心原点（px、y は下向き正）。</summary>
public readonly record struct ParticleInstance(
    long Index,
    double BirthSeconds,
    double AgeSeconds,
    double LifetimeSeconds,
    double X,
    double Y,
    double Radius,
    double Alpha);

/// <summary>パーティクルの解析的モデル。入力が同じなら出力は常に同じ（プラットフォーム非依存の整数ハッシュを使う）。</summary>
public static class ParticleModel
{
    /// <summary>同時に生きている粒子数の上限。発生量×寿命がこれを超える設定では決定的に間引く（番号の等間隔サンプリング）。</summary>
    public const int MaxAliveParticles = 2000;

    /// <summary>個体ごとの寿命係数の最大値（寿命 = 基本寿命 × 0.7〜1.3）。生存範囲の見積もりに使う。</summary>
    private const double MaxLifetimeFactor = 1.3;

    /// <summary>
    /// クリップ開始から localSeconds 秒時点の粒子一覧（番号の昇順）を返す。
    /// 発生源は画面下端中央（中心原点で (0, height/2)）。粒子は上向きに噴き上がり、
    /// 重力で放物線を描く。energy（0〜1、音源の帯域エネルギー平均）は粒子の
    /// 大きさだけを駆動する（発生時刻・軌道には影響しないため、音が無くても
    /// energy=0 として同じ式で決定的に描ける）。
    /// localSeconds が負・非有限なら空。幅・高さが 0 以下でも計算は行う（描画側が画面外になるだけ）。
    /// </summary>
    public static IReadOnlyList<ParticleInstance> Compute(
        VisualizationSettings settings, double localSeconds, int width, int height, double energy)
    {
        if (!double.IsFinite(localSeconds) || localSeconds < 0)
            return Array.Empty<ParticleInstance>();

        var rate = VisualizationSettings.ClampParticleRate(settings.ParticleRate);
        var lifetime = VisualizationSettings.ClampParticleLifetimeSeconds(settings.ParticleLifetimeSeconds);
        var speed = VisualizationSettings.ClampParticleSpeed(settings.ParticleSpeed);
        var gravity = VisualizationSettings.ClampParticleGravity(settings.ParticleGravity);
        var size = VisualizationSettings.ClampParticleSize(settings.ParticleSize);
        var gain = VisualizationSettings.ClampGain(settings.Gain);
        var e = double.IsFinite(energy) ? Math.Clamp(energy, 0, 1) : 0.0;

        // 生存し得る番号の範囲：発生時刻 n/rate <= t かつ age < 寿命の最大値。
        var nMax = (long)Math.Floor(localSeconds * rate);
        var earliestBirth = localSeconds - lifetime * MaxLifetimeFactor;
        var nMin = Math.Max(0L, (long)Math.Floor(Math.Max(0, earliestBirth) * rate));
        var rangeCount = nMax - nMin + 1;
        if (rangeCount <= 0)
            return Array.Empty<ParticleInstance>();
        var stride = rangeCount > MaxAliveParticles
            ? (long)Math.Ceiling((double)rangeCount / MaxAliveParticles)
            : 1L;

        var result = new List<ParticleInstance>((int)Math.Min(rangeCount, MaxAliveParticles));
        for (var n = nMin; n <= nMax; n += stride)
        {
            var (u1, u2, u3, u4) = Uniforms(settings.ParticleSeed, n);
            var birth = n / rate;
            var age = localSeconds - birth;
            var life = lifetime * (0.7 + 0.6 * u4);
            if (age < 0 || age >= life)
                continue;

            // 初速：横は ±45% のばらつき、上向きは基準速度の 0.7〜1.3 倍。
            var vx = (u1 - 0.5) * 2 * speed * 0.45;
            var vy0 = -speed * (0.7 + 0.6 * u2);
            var x = vx * age;
            var y = height / 2.0 + vy0 * age + 0.5 * gravity * age * age;
            var radius = size * 0.5 * (0.6 + 0.8 * u3) * (0.75 + 0.5 * e) * gain;
            // 不透明度：生まれて消えるまでサインカーブ（両端 0、寿命の真ん中で最大）。
            var alpha = Math.Sin(Math.PI * (age / life));
            result.Add(new ParticleInstance(n, birth, age, life, x, y, radius, alpha));
        }
        return result;
    }

    /// <summary>
    /// シードと粒子番号から 0〜1 の一様乱数を4つ作る（SplitMix64 系の整数ハッシュ。
    /// double の演算だけに頼らないため、プラットフォームが変わっても同じ値になる）。
    /// </summary>
    private static (double U1, double U2, double U3, double U4) Uniforms(int seed, long index)
    {
        unchecked
        {
            var z = (ulong)seed * 0x9E3779B97F4A7C15UL + (ulong)(index + 1) * 0xD1B54A32D192ED03UL;
            return (Next(ref z), Next(ref z), Next(ref z), Next(ref z));
        }

        static double Next(ref ulong z)
        {
            unchecked
            {
                z += 0x9E3779B97F4A7C15UL;
                var x = z;
                x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
                x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
                x ^= x >> 31;
                return (x >> 11) * (1.0 / 9007199254740992.0); // 2^53 で割って [0,1) にする。
            }
        }
    }
}
