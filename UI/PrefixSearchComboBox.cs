namespace WireNordAutomation.UI;

internal sealed class PrefixSearchComboBox : ComboBox
{
    private const int WmChar = 0x0102;
    private const int MinimumPrefixLength = 1;
    private static readonly TimeSpan PrefixTimeout = TimeSpan.FromMilliseconds(1200);

    private string _prefix = string.Empty;
    private DateTime _lastKeyUtc = DateTime.MinValue;

    public PrefixSearchComboBox()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
    }

    protected override void OnEnter(EventArgs e)
    {
        ResetPrefix();
        base.OnEnter(e);
    }

    protected override void OnDropDown(EventArgs e)
    {
        ResetPrefix();
        base.OnDropDown(e);
    }

    protected override void OnDataSourceChanged(EventArgs e)
    {
        ResetPrefix();
        base.OnDataSourceChanged(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmChar)
        {
            var keyChar = (char)m.WParam.ToInt32();
            if (HandleCharacter(keyChar))
            {
                return;
            }
        }

        base.WndProc(ref m);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        var keyCode = keyData & Keys.KeyCode;
        if (keyCode is Keys.Back or Keys.Delete or Keys.Escape)
        {
            ResetPrefix();
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Back or Keys.Delete or Keys.Escape)
        {
            ResetPrefix();
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        // Characters are handled in WndProc before the native ComboBox one-letter search can consume them.
        e.Handled = true;
    }

    private bool HandleCharacter(char keyChar)
    {
        if (char.IsControl(keyChar))
        {
            return true;
        }

        if (!char.IsLetterOrDigit(keyChar) && !char.IsWhiteSpace(keyChar) && keyChar != '-' && keyChar != '\'')
        {
            return true;
        }

        AppendPrefix(char.ToLowerInvariant(keyChar));
        return true;
    }

    private void AppendPrefix(char keyChar)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastKeyUtc) > PrefixTimeout)
        {
            _prefix = string.Empty;
        }

        _lastKeyUtc = now;
        _prefix += keyChar;

        if (_prefix.Length < MinimumPrefixLength)
        {
            return;
        }

        SelectFirstPrefixMatch(_prefix);
    }

    private void SelectFirstPrefixMatch(string prefix)
    {
        foreach (var item in Items.Cast<object>())
        {
            var candidate = item?.ToString();
            if (!string.IsNullOrWhiteSpace(candidate) &&
                candidate.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase))
            {
                SelectedItem = item;
                return;
            }
        }
    }

    private void ResetPrefix()
    {
        _prefix = string.Empty;
        _lastKeyUtc = DateTime.MinValue;
    }
}
