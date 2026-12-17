using System;
using System.Globalization;

namespace OniResourceBalance;

internal static class CalculatorExpression
{
    internal static bool TryEvaluate(string text, out double result, out bool divisionByZero)
    {
        result = 0;
        divisionByZero = false;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 96)
            return false;
        var parser = new Parser(text);
        try
        {
            result = parser.ReadSum();
            return parser.AtEnd() && !double.IsNaN(result) && !double.IsInfinity(result);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (DivideByZeroException)
        {
            divisionByZero = true;
            return false;
        }
    }

    private sealed class Parser
    {
        private readonly string text;
        private int cursor;

        internal Parser(string text) => this.text = text;

        internal double ReadSum()
        {
            double value = ReadProduct();
            while (true)
            {
                if (Take('+'))
                    value += ReadProduct();
                else if (Take('-') || Take('−'))
                    value -= ReadProduct();
                else
                    return value;
            }
        }

        private double ReadProduct()
        {
            double value = ReadOperand();
            while (true)
            {
                if (Take('*') || Take('×'))
                    value *= ReadOperand();
                else if (Take('/') || Take('÷'))
                {
                    double divisor = ReadOperand();
                    if (divisor == 0)
                        throw new DivideByZeroException();
                    value /= divisor;
                }
                else
                    return value;
            }
        }

        private double ReadOperand()
        {
            if (Take('+'))
                return ReadOperand();
            if (Take('-') || Take('−'))
                return -ReadOperand();
            double value;
            if (Take('(') || Take('（'))
            {
                value = ReadSum();
                if (!Take(')') && !Take('）'))
                    throw new FormatException();
            }
            else
            {
                SkipSpace();
                int start = cursor;
                while (cursor < text.Length && (char.IsDigit(text[cursor]) || text[cursor] == '.'))
                    cursor++;
                if (cursor < text.Length && (text[cursor] == 'e' || text[cursor] == 'E'))
                {
                    cursor++;
                    if (cursor < text.Length && (text[cursor] == '+' || text[cursor] == '-'))
                        cursor++;
                    while (cursor < text.Length && char.IsDigit(text[cursor]))
                        cursor++;
                }
                if (!double.TryParse(text.Substring(start, cursor - start), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value) || double.IsInfinity(value))
                    throw new FormatException();
            }
            return Take('%') || Take('％') ? value / 100 : value;
        }

        internal bool AtEnd()
        {
            SkipSpace();
            return cursor == text.Length;
        }

        private bool Take(char token)
        {
            SkipSpace();
            if (cursor == text.Length || text[cursor] != token)
                return false;
            cursor++;
            return true;
        }

        private void SkipSpace()
        {
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
                cursor++;
        }
    }
}
