using System.Windows.Forms;

namespace CouchRemote;

internal sealed class SetupWindow : Form
{
    private readonly RemoteHost host;
    private readonly ScreenDimmer dimmer;
    private readonly string storage;
    private readonly ComboBox interfaces = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly PictureBox qr = new() { SizeMode = PictureBoxSizeMode.CenterImage, Dock = DockStyle.Fill };
    private readonly TextBox url = new() { ReadOnly = true, Dock = DockStyle.Fill };
    private readonly Label status = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer clock = new() { Interval = 500 };
    private readonly NotifyIcon tray;
    private string? code;
    private DateTimeOffset expires;
    private bool exit;

    public SetupWindow(RemoteHost host, Network[] networks, string storage, ScreenDimmer dimmer)
    {
        this.host = host;
        this.dimmer = dimmer;
        this.storage = storage;
        Text = "Couch Remote";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(486, 550);
        MinimumSize = new Size(500, 589);
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(23, 27, 24);
        ForeColor = Color.FromArgb(234, 239, 230);
        Icon = SystemIcons.Application;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24), ColumnCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Add(layout, new Label { Text = "Couch Remote", Font = new Font("Segoe UI", 24, FontStyle.Bold), Dock = DockStyle.Fill }, 53);
        Add(layout, new Label { Text = "Σύνδεσε το κινητό στο ίδιο τοπικό δίκτυο με το PC.", Dock = DockStyle.Fill }, 29);
        interfaces.Dock = DockStyle.Fill;
        interfaces.Items.AddRange(networks);
        Add(layout, interfaces, 38);
        Add(layout, qr, null);
        Add(layout, url, 37);
        Add(layout, status, 40);
        Add(layout, Row(("Νέος κωδικός", NewCode), ("Αντιγραφή URL", CopyUrl)), 42);
        Add(layout, Row(("Πιστοποιητικό κινητού", Certificate), ("Αποσύνδεση κινητού", Revoke)), 42);
        Add(layout, Row(("Οδηγίες", Help), ("Απόκρυψη", Hide)), 42);
        Controls.Add(layout);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Άνοιγμα χειριστηρίου", null, (_, _) => Reveal());
        menu.Items.Add("Κατάργηση σκίασης οθονών", null, (_, _) => dimmer.Reset());
        menu.Items.Add("Αποσύνδεση κινητού", null, (_, _) => Revoke());
        menu.Items.Add("Έξοδος", null, (_, _) => { exit = true; Close(); });
        tray = new NotifyIcon { Icon = Icon, Text = Text, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Reveal();
        interfaces.SelectedIndexChanged += (_, _) => RefreshLink();
        if (networks.Length > 0)
            interfaces.SelectedIndex = 0;
        NewCode();
        clock.Tick += (_, _) =>
        {
            if (code is not null && !host.PairingOpen)
            {
                code = null;
                RefreshLink();
            }
            RefreshStatus();
        };
        clock.Start();
        FormClosing += (_, e) =>
        {
            if (!exit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }

    private static void Add(TableLayoutPanel layout, Control control, int? height)
    {
        layout.RowStyles.Add(height is { } pixels ? new RowStyle(SizeType.Absolute, pixels) : new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(control, 0, layout.RowCount++);
    }

    private static TableLayoutPanel Row(params (string Label, Action Action)[] items)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = items.Length, RowCount = 1 };
        for (var index = 0; index < items.Length; index++)
        {
            var (label, action) = items[index];
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / items.Length));
            var button = new Button
            {
                Text = label, Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(42, 51, 42), ForeColor = Color.FromArgb(235, 244, 224)
            };
            button.FlatAppearance.BorderColor = Color.FromArgb(68, 80, 68);
            button.Click += (_, _) => action();
            row.Controls.Add(button, index, 0);
        }
        return row;
    }

    private void NewCode()
    {
        code = interfaces.SelectedItem is Network ? host.OpenPairing() : null;
        expires = DateTimeOffset.UtcNow.AddMinutes(2);
        RefreshLink();
    }

    private void RefreshLink()
    {
        url.Text = interfaces.SelectedItem is Network network ? $"https://{network.Address}:{RemoteHost.Port}/" : "";
        var old = qr.Image;
        qr.Image = string.IsNullOrEmpty(url.Text) ? null : PairingQr.Draw(url.Text + (code is null ? "" : "#" + code));
        old?.Dispose();
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var paired = host.HasDevice ? "Υπάρχει συζευγμένο κινητό" : "Αναμονή σύζευξης";
        status.Text = interfaces.SelectedItem is null ? "Δεν βρέθηκε ενεργή ιδιωτική διεύθυνση IPv4."
            : code is null ? paired
            : $"Κωδικός {code}   ·   {Math.Max(0, (int)Math.Ceiling((expires - DateTimeOffset.UtcNow).TotalSeconds))} δευτ.";
    }

    private void CopyUrl()
    {
        if (url.Text.Length > 0)
            Clipboard.SetText(url.Text);
    }

    private void Certificate() => Program.Open(storage);

    private static void Help()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Οδηγίες.html");
        if (File.Exists(path))
            Program.Open(path);
    }

    private void Revoke()
    {
        host.Revoke();
        dimmer.Reset();
        code = null;
        RefreshLink();
    }

    private void Reveal()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            clock.Dispose();
            qr.Image?.Dispose();
            tray.Dispose();
        }
        base.Dispose(disposing);
    }
}

