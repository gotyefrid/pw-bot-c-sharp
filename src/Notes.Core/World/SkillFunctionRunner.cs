using System;
using System.Collections.Generic;
using Notes.Core.Memory;

namespace Notes.Core.World;

/// <summary>
/// Считает маленькую функцию скилла из памяти игры (мана) без вызова игры: читаем её код и выполняем сами, только чтение памяти.
/// <para>
/// Такие функции — короткий прямой код x86 без ветвлений и вызовов: «push ebp; mov ebp, esp; mov eax, [ebp+8]» (аргумент —
/// объект скилла, уровень у него +0x28), целая арифметика (lea, add, sub, shl, imul), SSE (movd, cvtdq2pd, mulsd, addsd,
/// cvtpd2ps, movss) или x87 (fild, fld, fstp), результат — float в ST0 перед «ret 4». Так у всех 423 разных функций маны
/// elementskill.dll Comeback 1.3.6 (разбор 05.12): 1569 скиллов — «fldz», 921 — «fld [число]», остальные — формулы от уровня.
/// </para>
/// Незнакомая инструкция, переход, чтение мимо памяти — null: бот ведёт себя как без стоимости.
/// </summary>
public static class SkillFunctionRunner
{
    private const int CodeSize = 128;
    private const int MaxSteps = 64;

    // Стек — понарошку, вдали от памяти игры: [esp] — адрес возврата, [esp+4] — аргумент
    private const uint StackTop = 0xFFFF_0000;
    private const uint StackSize = 0x1000;

    /// <summary>Результат функции (ST0 после ret); null — код не по силам или память не прочиталась.</summary>
    /// <param name="argument">Аргумент функции в стеке (объект скилла).</param>
    /// <param name="self">ecx (this) — описание скилла.</param>
    public static double? Run(IMemory memory, uint function, uint argument, uint self)
    {
        if (function == 0 || ReadCode(memory, function) is not { } code)
            return null;
        try
        {
            return new Machine(memory, code, argument, self).Run();
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    // Функция может стоять у конца доступной памяти — читаем сколько получится
    private static byte[]? ReadCode(IMemory memory, uint function)
    {
        for (var size = CodeSize; size >= 16; size /= 2)
        {
            var code = new byte[size];
            if (memory.TryRead(function, code, size))
                return code;
        }
        return null;
    }

    private sealed class Machine
    {
        private const int Eax = 0, Ecx = 1, Esp = 4;

        private readonly IMemory _memory;
        private readonly byte[] _code;
        private readonly uint[] _r = new uint[8];
        private readonly ulong[] _x = new ulong[8];   // младшие 64 бита регистров xmm
        private readonly List<double> _fpu = [];       // стек x87, ST0 — последний
        private readonly Dictionary<uint, uint> _stack = [];
        private int _at;

        public Machine(IMemory memory, byte[] code, uint argument, uint self)
        {
            _memory = memory;
            _code = code;
            _r[Esp] = StackTop;
            _r[Ecx] = self;
            _stack[StackTop + 4] = argument;
        }

        public double? Run()
        {
            for (var step = 0; step < MaxSteps; step++)
                if (Step())
                    return _fpu.Count > 0 ? _fpu[_fpu.Count - 1] : null;
            return null;
        }

        private static NotSupportedException Unknown => new();

        private byte Next() => _at < _code.Length ? _code[_at++] : throw Unknown;

        private uint Imm32() => (uint)(Next() | Next() << 8 | Next() << 16 | Next() << 24);

        private uint Imm8() => (uint)(sbyte)Next();

        // Операнд r/m: регистр (Reg ≥ 0) или адрес в памяти (Reg = -1); Field — поле reg байта ModRM
        private (int Reg, uint Address, int Field) ModRm()
        {
            var modrm = Next();
            int mod = modrm >> 6, field = (modrm >> 3) & 7, rm = modrm & 7;
            if (mod == 3)
                return (rm, 0, field);

            uint address;
            if (rm == 4)
            {
                var sib = Next();
                int scale = sib >> 6, index = (sib >> 3) & 7, b = sib & 7;
                address = index == 4 ? 0 : _r[index] << scale;
                address += b == 5 && mod == 0 ? Imm32() : _r[b];
            }
            else if (rm == 5 && mod == 0)
            {
                return (-1, Imm32(), field);
            }
            else
            {
                address = _r[rm];
            }

            if (mod == 1)
                address += Imm8();
            else if (mod == 2)
                address += Imm32();
            return (-1, address, field);
        }

        private static bool InStack(uint address) => address >= StackTop - StackSize && address < StackTop + 0x40;

        private uint Read32(uint address)
        {
            if (InStack(address))
                return _stack.TryGetValue(address, out var v) ? v : 0;
            return _memory.TryReadUInt32(address, out var value) ? value : throw Unknown;
        }

        private ulong Read64(uint address) => Read32(address) | (ulong)Read32(address + 4) << 32;

        private void Write32(uint address, uint value)
        {
            if (!InStack(address))
                throw Unknown; // память игры не трогаем
            _stack[address] = value;
        }

        private void Write64(uint address, ulong value)
        {
            Write32(address, (uint)value);
            Write32(address + 4, (uint)(value >> 32));
        }

        private uint Get((int Reg, uint Address, int Field) o) => o.Reg >= 0 ? _r[o.Reg] : Read32(o.Address);

        private void Set((int Reg, uint Address, int Field) o, uint value)
        {
            if (o.Reg >= 0)
                _r[o.Reg] = value;
            else
                Write32(o.Address, value);
        }

        private ulong Get64((int Reg, uint Address, int Field) o) => o.Reg >= 0 ? _x[o.Reg] : Read64(o.Address);

        private uint GetLow32((int Reg, uint Address, int Field) o) => o.Reg >= 0 ? (uint)_x[o.Reg] : Read32(o.Address);

        private static double D(ulong bits) => BitConverter.Int64BitsToDouble((long)bits);

        private static ulong Bits(double value) => (ulong)BitConverter.DoubleToInt64Bits(value);

        private static float F(uint bits) => BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);

        private static uint Bits(float value) => BitConverter.ToUInt32(BitConverter.GetBytes(value), 0);

        private static uint Alu(int kind, uint a, uint b) => kind switch
        {
            0 => a + b,
            1 => a | b,
            4 => a & b,
            5 => a - b,
            6 => a ^ b,
            _ => throw Unknown,
        };

        private static uint Shift(int kind, uint value, int count) => kind switch
        {
            4 => value << count,
            5 => value >> count,
            7 => (uint)((int)value >> count),
            _ => throw Unknown,
        };

        private double Pop()
        {
            if (_fpu.Count == 0)
                throw Unknown;
            var v = _fpu[_fpu.Count - 1];
            _fpu.RemoveAt(_fpu.Count - 1);
            return v;
        }

        private double St0 => _fpu.Count > 0 ? _fpu[_fpu.Count - 1] : throw Unknown;

        private static double Fpu(int kind, double st, double m) => kind switch
        {
            0 => st + m,
            1 => st * m,
            4 => st - m,
            5 => m - st,
            6 => st / m,
            7 => m / st,
            _ => throw Unknown,
        };

        // Одна инструкция; true — дошли до ret
        private bool Step()
        {
            byte prefix = 0;
            var op = Next();
            while (op is 0x66 or 0xF2 or 0xF3)
            {
                prefix = op;
                op = Next();
            }

            if (op == 0x0F)
            {
                TwoByte(prefix, Next());
                return false;
            }
            if (prefix != 0)
                throw Unknown;

            switch (op)
            {
                case >= 0x50 and <= 0x57:
                    _r[Esp] -= 4;
                    Write32(_r[Esp], _r[op - 0x50]);
                    return false;
                case >= 0x58 and <= 0x5F:
                    _r[op - 0x58] = Read32(_r[Esp]);
                    _r[Esp] += 4;
                    return false;
                case >= 0xB8 and <= 0xBF:
                    _r[op - 0xB8] = Imm32();
                    return false;
                case 0x90:
                    return false;
                case 0xC2:
                case 0xC3:
                    return true;

                // add/or/and/sub/xor: r/m, r (чётные) и r, r/m (+2)
                case 0x01 or 0x09 or 0x21 or 0x29 or 0x31:
                {
                    var o = ModRm();
                    Set(o, Alu(op >> 3, Get(o), _r[o.Field]));
                    return false;
                }
                case 0x03 or 0x0B or 0x23 or 0x2B or 0x33:
                {
                    var o = ModRm();
                    _r[o.Field] = Alu(op >> 3, _r[o.Field], Get(o));
                    return false;
                }
                // те же с eax и числом
                case 0x05 or 0x0D or 0x25 or 0x2D or 0x35:
                    _r[Eax] = Alu(op >> 3, _r[Eax], Imm32());
                    return false;
                case 0x81 or 0x83:
                {
                    var o = ModRm();
                    Set(o, Alu(o.Field, Get(o), op == 0x81 ? Imm32() : Imm8()));
                    return false;
                }
                case 0x69 or 0x6B:
                {
                    var o = ModRm();
                    _r[o.Field] = (uint)((int)Get(o) * (int)(op == 0x69 ? Imm32() : Imm8()));
                    return false;
                }
                case 0x8B:
                {
                    var o = ModRm();
                    _r[o.Field] = Get(o);
                    return false;
                }
                case 0x89:
                {
                    var o = ModRm();
                    Set(o, _r[o.Field]);
                    return false;
                }
                case 0x8D:
                {
                    var o = ModRm();
                    if (o.Reg >= 0)
                        throw Unknown;
                    _r[o.Field] = o.Address;
                    return false;
                }
                case 0xC1 or 0xD1:
                {
                    var o = ModRm();
                    Set(o, Shift(o.Field, Get(o), op == 0xC1 ? Next() & 31 : 1));
                    return false;
                }
                case 0xF7:
                {
                    var o = ModRm();
                    Set(o, o.Field switch { 2 => ~Get(o), 3 => (uint)-(int)Get(o), _ => throw Unknown });
                    return false;
                }

                // x87
                case 0xD9 when _at < _code.Length && _code[_at] >= 0xC0:
                    switch (Next())
                    {
                        case 0xEE: _fpu.Add(0); break;
                        case 0xE8: _fpu.Add(1); break;
                        case 0xE0: _fpu.Add(-Pop()); break;
                        case 0xE1: _fpu.Add(Math.Abs(Pop())); break;
                        default: throw Unknown;
                    }
                    return false;
                case 0xD9:
                {
                    var o = ModRm();
                    if (o.Reg >= 0)
                        throw Unknown;
                    switch (o.Field)
                    {
                        case 0: _fpu.Add(F(Read32(o.Address))); break;
                        case 2: Write32(o.Address, Bits((float)St0)); break;
                        case 3: Write32(o.Address, Bits((float)Pop())); break;
                        default: throw Unknown;
                    }
                    return false;
                }
                case 0xDD:
                {
                    var o = ModRm();
                    if (o.Reg >= 0)
                        throw Unknown;
                    switch (o.Field)
                    {
                        case 0: _fpu.Add(D(Read64(o.Address))); break;
                        case 2: Write64(o.Address, Bits(St0)); break;
                        case 3: Write64(o.Address, Bits(Pop())); break;
                        default: throw Unknown;
                    }
                    return false;
                }
                case 0xDB:
                {
                    var o = ModRm();
                    if (o.Reg >= 0 || o.Field != 0)
                        throw Unknown;
                    _fpu.Add((int)Read32(o.Address));
                    return false;
                }
                case 0xD8 or 0xDC:
                {
                    var o = ModRm();
                    if (o.Reg >= 0)
                        throw Unknown;
                    var m = op == 0xD8 ? F(Read32(o.Address)) : D(Read64(o.Address));
                    _fpu.Add(Fpu(o.Field, Pop(), m));
                    return false;
                }
                // faddp, fmulp, fsubp, fdivp… st1, st0 (как пишет MSVC): st1 = st1 ∘ st0, st0 снять
                case 0xDE:
                {
                    var b = Next();
                    var st0 = Pop();
                    var st1 = Pop();
                    _fpu.Add(b switch
                    {
                        0xC1 => st1 + st0,
                        0xC9 => st1 * st0,
                        0xE9 => st1 - st0,
                        0xE1 => st0 - st1,
                        0xF9 => st1 / st0,
                        0xF1 => st0 / st1,
                        _ => throw Unknown,
                    });
                    return false;
                }
                default:
                    throw Unknown;
            }
        }

        // SSE и imul r, r/m: 0F xx с префиксом (66, F2, F3) или без
        private void TwoByte(byte prefix, byte op)
        {
            var o = ModRm();
            var x = o.Field;
            switch (prefix, op)
            {
                case (0, 0xAF):
                    _r[x] = (uint)((int)_r[x] * (int)Get(o));
                    break;
                case (0 or 0x66, 0x28):            // movaps / movapd
                    _x[x] = Get64(o);
                    break;
                case (0 or 0x66, 0x57):            // xorps / xorpd
                    _x[x] ^= Get64(o);
                    break;
                case (0x66, 0x6E):                 // movd xmm, r/m32
                    _x[x] = Get(o);
                    break;
                case (0x66, 0x7E):                 // movd r/m32, xmm
                    Set(o, (uint)_x[x]);
                    break;
                case (0x66, 0x5A):                 // cvtpd2ps
                    _x[x] = Bits((float)D(Get64(o)));
                    break;
                case (0, 0x5A):                    // cvtps2pd
                    _x[x] = Bits((double)F(GetLow32(o)));
                    break;
                case (0xF3, 0xE6):                 // cvtdq2pd
                    _x[x] = Bits((double)(int)GetLow32(o));
                    break;
                case (0xF2, 0x10):                 // movsd xmm, xmm/m64
                    _x[x] = Get64(o);
                    break;
                case (0xF2, 0x11):                 // movsd xmm/m64, xmm
                    if (o.Reg >= 0)
                        _x[o.Reg] = _x[x];
                    else
                        Write64(o.Address, _x[x]);
                    break;
                case (0xF2, 0x58 or 0x59 or 0x5C or 0x5E or 0x5D or 0x5F):
                    _x[x] = Bits(Scalar(op, D(_x[x]), D(Get64(o))));
                    break;
                case (0xF2, 0x5A):                 // cvtsd2ss
                    _x[x] = _x[x] & 0xFFFF_FFFF_0000_0000 | Bits((float)D(Get64(o)));
                    break;
                case (0xF2, 0x2A):                 // cvtsi2sd
                    _x[x] = Bits((double)(int)Get(o));
                    break;
                case (0xF2, 0x2C):                 // cvttsd2si
                    _r[x] = (uint)(int)D(Get64(o));
                    break;
                case (0xF3, 0x10):                 // movss xmm, xmm/m32
                    _x[x] = o.Reg >= 0 ? _x[x] & 0xFFFF_FFFF_0000_0000 | (uint)_x[o.Reg] : Read32(o.Address);
                    break;
                case (0xF3, 0x11):                 // movss xmm/m32, xmm
                    if (o.Reg >= 0)
                        _x[o.Reg] = _x[o.Reg] & 0xFFFF_FFFF_0000_0000 | (uint)_x[x];
                    else
                        Write32(o.Address, (uint)_x[x]);
                    break;
                case (0xF3, 0x58 or 0x59 or 0x5C or 0x5E or 0x5D or 0x5F):
                    _x[x] = _x[x] & 0xFFFF_FFFF_0000_0000 | Bits((float)Scalar(op, F((uint)_x[x]), F(GetLow32(o))));
                    break;
                case (0xF3, 0x5A):                 // cvtss2sd
                    _x[x] = Bits((double)F(GetLow32(o)));
                    break;
                case (0xF3, 0x2A):                 // cvtsi2ss
                    _x[x] = _x[x] & 0xFFFF_FFFF_0000_0000 | Bits((float)(int)Get(o));
                    break;
                case (0xF3, 0x2C):                 // cvttss2si
                    _r[x] = (uint)(int)F(GetLow32(o));
                    break;
                default:
                    throw Unknown;
            }
        }

        private static double Scalar(byte op, double a, double b) => op switch
        {
            0x58 => a + b,
            0x59 => a * b,
            0x5C => a - b,
            0x5E => a / b,
            0x5D => Math.Min(a, b),
            _ => Math.Max(a, b),
        };
    }
}
