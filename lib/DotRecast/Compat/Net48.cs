// Заменители того, чего нет в .NET Framework 4.8 (DotRecast написан под netstandard2.1+).
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace System
{
    internal static class MathF
    {
        public const float PI = (float)Math.PI;
        public static float Abs(float x) => Math.Abs(x);
        public static float Sqrt(float x) => (float)Math.Sqrt(x);
        public static float Sin(float x) => (float)Math.Sin(x);
        public static float Cos(float x) => (float)Math.Cos(x);
        public static float Tan(float x) => (float)Math.Tan(x);
        public static float Atan(float x) => (float)Math.Atan(x);
        public static float Atan2(float y, float x) => (float)Math.Atan2(y, x);
        public static float Acos(float x) => (float)Math.Acos(x);
        public static float Asin(float x) => (float)Math.Asin(x);
        public static float Floor(float x) => (float)Math.Floor(x);
        public static float Ceiling(float x) => (float)Math.Ceiling(x);
        public static float Round(float x) => (float)Math.Round(x);
        public static float Min(float a, float b) => Math.Min(a, b);
        public static float Max(float a, float b) => Math.Max(a, b);
        public static float Pow(float a, float b) => (float)Math.Pow(a, b);
        public static float Log(float x) => (float)Math.Log(x);
        public static float Exp(float x) => (float)Math.Exp(x);
        public static int Sign(float x) => Math.Sign(x);
    }

    internal static class RcCompat
    {
        public static int Clamp(int v, int min, int max) => v < min ? min : v > max ? max : v;
        public static long Clamp(long v, long min, long max) => v < min ? min : v > max ? max : v;
        public static float Clamp(float v, float min, float max) => v < min ? min : v > max ? max : v;
        public static double Clamp(double v, double min, double max) => v < min ? min : v > max ? max : v;

        public static void Fill<T>(T[] array, T value)
        {
            for (var i = 0; i < array.Length; i++)
                array[i] = value;
        }

        public static void Fill<T>(T[] array, T value, int start, int count)
        {
            for (var i = start; i < start + count; i++)
                array[i] = value;
        }

        public static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        public static int Hash(params object[] values)
        {
            unchecked
            {
                var h = 17;
                foreach (var v in values)
                    h = h * 31 + (v?.GetHashCode() ?? 0);
                return h;
            }
        }

        // Фиксированные массивы DotRecast — только локальные переменные (стек), поэтому указатель на них не уедет при сборке мусора.
        public static unsafe Span<T> CreateSpan<T>(scoped ref T first, int length) where T : unmanaged
            => new(Unsafe.AsPointer(ref first), length);

        public static bool TryDequeue<T>(this Queue<T> queue, out T result)
        {
            if (queue.Count > 0)
            {
                result = queue.Dequeue();
                return true;
            }

            result = default;
            return false;
        }
    }

    internal readonly struct Index
    {
        private readonly int _value;

        public Index(int value, bool fromEnd = false) => _value = fromEnd ? ~value : value;

        public static implicit operator Index(int value) => new(value);

        public int GetOffset(int length) => _value < 0 ? length + _value + 1 : _value;
    }

    internal readonly struct Range
    {
        public Index Start { get; }
        public Index End { get; }

        public Range(Index start, Index end)
        {
            Start = start;
            End = end;
        }

        public static Range StartAt(Index start) => new(start, new Index(0, true));
        public static Range EndAt(Index end) => new(new Index(0), end);
        public static Range All => new(new Index(0), new Index(0, true));
    }
}
