using System.Text;

namespace MyShell.Modules.Terminal;

internal sealed class TerminalTranscript(bool atLineStart)
{
    private enum State { Text, Escape, EscapeIntermediate, Csi, ControlString, StringEscape }

    private State state;
    private bool pendingCarriageReturn;
    private bool osc;

    public string Append(string text, string? timestamp, bool discard)
    {
        var result = new StringBuilder(discard ? 0 : text.Length);
        foreach (char value in text)
        {
            if (!IsPrintable(value) || discard) continue;
            if (pendingCarriageReturn || value == '\n')
            {
                result.AppendLine();
                pendingCarriageReturn = false;
                atLineStart = true;
                if (value == '\n') continue;
            }
            if (value == '\r')
            {
                pendingCarriageReturn = true;
                continue;
            }
            if (atLineStart && timestamp is not null) result.Append('[').Append(timestamp).Append("] ");
            result.Append(value);
            atLineStart = false;
        }
        return result.ToString();
    }

    public string CompleteLine()
    {
        if (atLineStart && !pendingCarriageReturn) return "";
        atLineStart = true;
        pendingCarriageReturn = false;
        return Environment.NewLine;
    }

    public string Finish() => pendingCarriageReturn ? CompleteLine() : "";

    private bool IsPrintable(char value)
    {
        // ECMA-48 control sequences can span separate device reads.
        if (value is '\u0018' or '\u001a')
        {
            state = State.Text;
            return false;
        }

        switch (state)
        {
            case State.ControlString:
            case State.StringEscape:
                if (value == '\u009c' || (osc && value == '\a') || (state == State.StringEscape && value == '\\'))
                    state = State.Text;
                else
                    state = value == '\u001b' ? State.StringEscape : State.ControlString;
                return false;
            case State.Csi:
                if (value == '\u001b') state = State.Escape;
                else if (value is >= '@' and <= '~') state = State.Text;
                return value is '\r' or '\n' or '\t';
            case State.EscapeIntermediate:
                if (value == '\u001b') state = State.Escape;
                else if (value is >= '0' and <= '~') state = State.Text;
                return value is '\r' or '\n' or '\t';
            case State.Escape:
                if (value is ']' or 'P' or 'X' or '^' or '_') StartString(value == ']');
                else if (value == '[') state = State.Csi;
                else if (value is >= ' ' and <= '/') state = State.EscapeIntermediate;
                else if (value != '\u001b') state = State.Text;
                return value is '\r' or '\n' or '\t';
            default:
                if (value == '\u001b') state = State.Escape;
                else if (value == '\u009b') state = State.Csi;
                else if (value is '\u0090' or '\u0098' or '\u009d' or '\u009e' or '\u009f') StartString(value == '\u009d');
                else return !char.IsControl(value) || value is '\r' or '\n' or '\t';
                return false;
        }
    }

    private void StartString(bool isOsc)
    {
        osc = isOsc;
        state = State.ControlString;
    }
}
