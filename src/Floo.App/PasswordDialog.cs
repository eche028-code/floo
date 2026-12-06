using System.ComponentModel;
using System.Diagnostics;
using Floo.Core.Net;
using Floo.Core.Security;

namespace Floo.App;

internal enum PasswordMode
{
    /// <summary>No password yet: choose one.</summary>
    Create,

    /// <summary>Type the password to open the admin panel.</summary>
    Enter,

    /// <summary>Replace the password with a new one.</summary>
    Change,
}

/// <summary>
/// Asks for the admin panel's password. The password is checked by the Floo service, never
/// here: this window only collects it, sends it, and shows the service's answer.
/// Closes with <see cref="DialogResult.OK"/> once the service has accepted it, and with
/// <see cref="DialogResult.Retry"/> after an administrator has removed a forgotten password.
/// </summary>
internal sealed class PasswordDialog : Form
{
    private readonly PasswordMode _mode;
    private readonly TextBox _current = PasswordBox();
    private readonly TextBox _next = PasswordBox();
    private readonly TextBox _confirm = PasswordBox();
    private readonly Label _error = new();
    private readonly Button _ok = new();
    private readonly Button _cancel = new();
    private bool _busy;

    public PasswordDialog(PasswordMode mode)
    {
        _mode = mode;
        Text = "Floo admin panel";
        Icon = Theme.AppIcon;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;

        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(24, 20, 24, 16),
            Dock = DockStyle.Fill,
        };

        layout.Controls.Add(new Label
        {
            Text = mode switch
            {
                PasswordMode.Create => "Choose an admin password",
                PasswordMode.Change => "Change the admin password",
                _ => "Enter the admin password",
            },
            Font = Theme.Heading,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6),
        });

        var explanation = mode switch
        {
            PasswordMode.Create =>
                "The admin panel decides which of your PCs may connect to this one, and which this PC may connect to. " +
                $"Choose a password of at least {AdminPassword.MinLength} characters. You need it each time you open the panel, on this PC.",
            PasswordMode.Change => string.Empty,
            _ => "This PC's admin panel is protected by a password.",
        };
        if (explanation.Length > 0)
        {
            layout.Controls.Add(new Label
            {
                Text = explanation,
                ForeColor = Theme.Muted,
                AutoSize = true,
                MaximumSize = new Size(380, 0),
                Margin = new Padding(0, 0, 0, 10),
            });
        }

        switch (mode)
        {
            case PasswordMode.Enter:
                AddField(layout, "Password", _current);
                break;
            case PasswordMode.Create:
                AddField(layout, "New password", _next);
                AddField(layout, "Type it again", _confirm);
                break;
            case PasswordMode.Change:
                AddField(layout, "Current password", _current);
                AddField(layout, "New password", _next);
                AddField(layout, "Type it again", _confirm);
                break;
        }

        _error.AutoSize = true;
        _error.ForeColor = Theme.ErrorText;
        _error.MaximumSize = new Size(380, 0);
        _error.Margin = new Padding(0, 4, 0, 0);
        _error.Visible = false;
        layout.Controls.Add(_error);

        if (mode == PasswordMode.Enter)
        {
            var forgot = new LinkLabel
            {
                Text = "Forgot it?",
                AutoSize = true,
                LinkColor = Theme.Accent,
                ActiveLinkColor = Theme.Accent,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Margin = new Padding(0, 6, 0, 0),
            };
            forgot.LinkClicked += async (_, _) => await ForgotAsync();
            layout.Controls.Add(forgot);
        }

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 16, 0, 0),
        };
        _ok.Text = mode switch
        {
            PasswordMode.Create => "Set password",
            PasswordMode.Change => "Change password",
            _ => "Open",
        };
        _cancel.Text = "Cancel";
        foreach (var button in new[] { _cancel, _ok })
        {
            button.AutoSize = true;
            button.MinimumSize = new Size(88, 30);
            button.Margin = new Padding(8, 0, 0, 0);
            button.UseVisualStyleBackColor = true;
            buttons.Controls.Add(button);
        }

        _cancel.DialogResult = DialogResult.Cancel;
        _ok.Click += async (_, _) => await SubmitAsync();
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = _cancel;
    }

    /// <summary>The password the service now accepts: the one typed in, or the new one.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Password { get; private set; } = string.Empty;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        (_mode == PasswordMode.Create ? _next : _current).Focus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The service is still deciding; closing now would leave its answer unread.
        e.Cancel = _busy;
        base.OnFormClosing(e);
    }

    private async Task SubmitAsync()
    {
        if (_busy)
        {
            return;
        }

        if (_mode == PasswordMode.Enter && _current.Text.Length == 0)
        {
            ShowError("Type the password.", _current);
            return;
        }

        if (_mode != PasswordMode.Enter)
        {
            if (AdminPassword.Problem(_next.Text) is { } problem)
            {
                ShowError(problem, _next);
                return;
            }

            if (_next.Text != _confirm.Text)
            {
                ShowError("The two new passwords are different.", _confirm);
                return;
            }
        }

        SetBusy(true);
        var reply = _mode switch
        {
            PasswordMode.Enter => await LocalAccess.UnlockAsync(_current.Text),
            PasswordMode.Create => await LocalAccess.SetPasswordAsync(string.Empty, _next.Text),
            _ => await LocalAccess.SetPasswordAsync(_current.Text, _next.Text),
        };
        SetBusy(false);

        if (IsDisposed)
        {
            return;
        }

        if (!reply.Ok)
        {
            ShowError(reply.Error ?? "The Floo service refused.", _mode == PasswordMode.Create ? _next : _current);
            return;
        }

        Password = _mode == PasswordMode.Enter ? _current.Text : _next.Text;
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>
    /// Offers to remove a forgotten password. Only an administrator can: Floo starts itself
    /// again with administrator rights to ask the service, after Windows' own prompt.
    /// </summary>
    private async Task ForgotAsync()
    {
        var reset = new TaskDialogButton("Remove the password");
        var page = new TaskDialogPage
        {
            Caption = "Floo",
            Heading = "Forgot the admin password?",
            Text = "An administrator of this PC can remove it. The next person to open the admin panel then chooses a new one. " +
                   "The panel's settings stay as they are.\n\nWindows will ask for administrator rights.",
            Buttons = { reset, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
        };
        if (TaskDialog.ShowDialog(this, page) != reset)
        {
            return;
        }

        try
        {
            using var elevated = Process.Start(new ProcessStartInfo(Environment.ProcessPath ?? Application.ExecutablePath)
            {
                UseShellExecute = true,
                Verb = "runas",
                ArgumentList = { Program.ResetPasswordArgument },
            });
            if (elevated is null)
            {
                return;
            }

            SetBusy(true);
            await elevated.WaitForExitAsync();
            SetBusy(false);
            if (elevated.ExitCode == 0)
            {
                DialogResult = DialogResult.Retry;
                Close();
            }
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            ShowError("Cancelled at the Windows prompt. The password is unchanged.", _current);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (IsDisposed)
        {
            return;
        }

        UseWaitCursor = busy;
        foreach (var control in new Control[] { _current, _next, _confirm, _ok, _cancel })
        {
            control.Enabled = !busy;
        }
    }

    private void ShowError(string text, TextBox focus)
    {
        _error.Text = text;
        _error.Visible = true;
        focus.Focus();
        focus.SelectAll();
    }

    private static void AddField(TableLayoutPanel layout, string label, TextBox box)
    {
        layout.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 6, 0, 2) });
        layout.Controls.Add(box);
    }

    private static TextBox PasswordBox() => new()
    {
        UseSystemPasswordChar = true,
        Width = 300,
        MaxLength = AdminPassword.MaxLength,
        Margin = new Padding(0, 0, 0, 4),
    };
}
