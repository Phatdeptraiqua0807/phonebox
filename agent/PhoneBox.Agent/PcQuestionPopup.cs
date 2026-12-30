#if WINDOWS
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using WinKeys = System.Windows.Forms.Keys;
using WinTimer = System.Windows.Forms.Timer;

namespace PhoneBox.Agent;

/// <summary>
/// Synchronized native Windows 11 desktop question popup sharing <see cref="ApprovalStore"/> directly with the phone.
/// Whenever Antigravity (or another agent) offers an interactive question, it appears simultaneously on both PC and
/// phone: answering or stepping Back on either device immediately updates or dismisses the other.
/// </summary>
public sealed class PcQuestionPopup : IHostedService, IDisposable
{
    private readonly ApprovalStore _approvals;
    private readonly ILogger<PcQuestionPopup> _log;
    private readonly Lock _uiGate = new();
    private Thread? _thread;
    private ApplicationContext? _ctx;
    private PcQuestionForm? _form;
    private ManualResetEventSlim? _ready;
    private volatile bool _disposed;

    public PcQuestionPopup(ApprovalStore approvals, ILogger<PcQuestionPopup> log)
    {
        _approvals = approvals;
        _log = log;
    }

    public Task StartAsync(CancellationToken ct)
    {
        // Defer creating the STA WinForms thread & Form HWND until the first question arrives so idle startup uses 0 UI threads/handles.
        _approvals.Offered += OnOffered;
        _approvals.Resolved += OnResolved;
        return Task.CompletedTask;
    }

    private PcQuestionForm? EnsureForm()
    {
        var f = _form;
        if (f is not null && !f.IsDisposed && f.IsHandleCreated) return f;
        ManualResetEventSlim? waitEvt = null;
        lock (_uiGate)
        {
            if (_disposed) return null;
            f = _form;
            if (f is not null && !f.IsDisposed && f.IsHandleCreated) return f;
            if (_thread is null || !_thread.IsAlive)
            {
                _ready?.Dispose();
                _ready = new ManualResetEventSlim(false);
                waitEvt = _ready;
                _thread = new Thread(RunUiLoop) { IsBackground = true, Name = "pc-question-ui" };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
            }
            else
            {
                waitEvt = _ready;
            }
        }
        waitEvt?.Wait(2000);
        f = _form;
        return f is not null && !f.IsDisposed && f.IsHandleCreated ? f : null;
    }

    public Task StopAsync(CancellationToken ct)
    {
        _approvals.Offered -= OnOffered;
        _approvals.Resolved -= OnResolved;
        try
        {
            var f = _form;
            if (f is not null && !f.IsDisposed && f.IsHandleCreated)
                f.BeginInvoke(() => { f.CloseForShutdown(); _ctx?.ExitThread(); });
        }
        catch { }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _approvals.Offered -= OnOffered;
        _approvals.Resolved -= OnResolved;
    }

    private void OnOffered(Approval card)
    {
        if (_disposed) return;
        if (card.Kind != "question") return;
        if ((card.Options is null || card.Options.Length == 0) && !card.Custom) return;

        var f = EnsureForm();
        if (f is null) return;
        try { f.BeginInvoke(() => f.ShowCard(card)); }
        catch (Exception ex) { _log.LogDebug("pc-question show failed: {Msg}", ex.Message); }
    }

    private void OnResolved(string id)
    {
        if (_disposed) return;
        var f = _form;
        if (f is null || f.IsDisposed || !f.IsHandleCreated) return;
        try { f.BeginInvoke(() => f.ScheduleHideIfCurrent(id)); }
        catch { }
    }

    private void RunUiLoop()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => _log.LogWarning("pc-question ui: {Msg}", e.Exception.Message);
        Application.EnableVisualStyles();
        _form = new PcQuestionForm(_approvals);
        _ = _form.Handle; // Create HWND on this STA thread without showing yet.
        _ctx = new ApplicationContext();
        _ready?.Set();
        Application.Run(_ctx);
    }

    private sealed class PcQuestionForm : Form
    {
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;
        private const int SwShowNoActivate = 4;
        private static readonly IntPtr HwndTopMost = new(-1);
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoSize = 0x0001;
        private const int WmNcLButtonDown = 0x00A1;
        private const int HtCaption = 0x0002;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private static readonly Color BgOuter = Color.FromArgb(248, 250, 252);
        private static readonly Color BgCard = Color.White;
        private static readonly Color BgHover = Color.FromArgb(241, 245, 249);
        private static readonly Color BgPicked = Color.FromArgb(236, 244, 240);
        private static readonly Color BdHairline = Color.FromArgb(203, 213, 225);
        private static readonly Color BdActive = Color.FromArgb(15, 23, 42);
        private static readonly Color InkPrimary = Color.FromArgb(15, 23, 42);
        private static readonly Color InkSecondary = Color.FromArgb(71, 85, 105);
        private static readonly Color InkMuted = Color.FromArgb(100, 116, 139);
        private static readonly Color AccentGreen = Color.FromArgb(34, 165, 104);

        private readonly ApprovalStore _approvals;
        private readonly Panel _header;
        private readonly Label _titleLabel;
        private readonly Label _syncLabel;
        private readonly Label _timeLabel;
        private readonly Button _closeBtn;
        private readonly Label _questionLabel;
        private readonly Label _hintLabel;
        private readonly FlowLayoutPanel _optionsHost;
        private readonly Panel _customRow;
        private readonly TextBox _customInput;
        private readonly Button _sendBtn;
        private readonly Panel _footer;
        private readonly Button _backBtn;
        private readonly Button _ideBtn;
        private readonly WinTimer _countdownTimer;
        private readonly WinTimer _hideTimer;

        private Approval? _current;
        private readonly HashSet<string> _multiPicked = new(StringComparer.Ordinal);
        private readonly List<(ApprovalOption Opt, Panel Card, Label Badge, Label Tag)> _optionRows = [];
        private bool _userDragged;
        private bool _shuttingDown;

        protected override bool ShowWithoutActivation => true;

        public PcQuestionForm(ApprovalStore approvals)
        {
            _approvals = approvals;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            BackColor = BgOuter;
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            Padding = new Padding(1);

            // Header bar (draggable)
            _header = new Panel
            {
                Dock = DockStyle.Top,
                Height = 40,
                BackColor = Color.White,
                Padding = new Padding(14, 0, 10, 0),
                Cursor = Cursors.SizeAll,
            };
            _header.Paint += (_, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawLine(p, 0, _header.Height - 1, _header.Width, _header.Height - 1);
                using var b = new SolidBrush(AccentGreen);
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.FillEllipse(b, 14, 16, 8, 8);
            };
            _header.MouseDown += (_, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                _userDragged = true;
                ReleaseCapture();
                SendMessage(Handle, WmNcLButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
            };

            _titleLabel = new Label
            {
                AutoSize = true,
                Location = new Point(28, 11),
                Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold),
                ForeColor = InkPrimary,
                BackColor = Color.Transparent,
            };
            _syncLabel = new Label
            {
                AutoSize = true,
                Text = "· PC & Điện thoại",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = InkMuted,
                BackColor = Color.Transparent,
            };
            _closeBtn = new Button
            {
                Text = "✕",
                Dock = DockStyle.Right,
                Width = 30,
                FlatStyle = FlatStyle.Flat,
                ForeColor = InkMuted,
                BackColor = Color.White,
                Cursor = Cursors.Hand,
                TabStop = false,
            };
            _closeBtn.FlatAppearance.BorderSize = 0;
            _closeBtn.FlatAppearance.MouseOverBackColor = BgHover;
            _closeBtn.Click += (_, _) => Hide();

            _timeLabel = new Label
            {
                Dock = DockStyle.Right,
                Width = 48,
                TextAlign = ContentAlignment.MiddleRight,
                Font = new Font("Consolas", 8.5f),
                ForeColor = InkMuted,
                BackColor = Color.Transparent,
                Padding = new Padding(0, 0, 4, 0),
            };
            _header.Controls.Add(_titleLabel);
            _header.Controls.Add(_syncLabel);
            _header.Controls.Add(_timeLabel);
            _header.Controls.Add(_closeBtn);

            // Question text + hint
            var qPanel = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(16, 12, 16, 6),
                BackColor = BgOuter,
            };
            _questionLabel = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                MaximumSize = new Size(440, 0),
                Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Bold),
                ForeColor = InkPrimary,
                BackColor = Color.Transparent,
            };
            _hintLabel = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                MaximumSize = new Size(440, 0),
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = InkSecondary,
                Padding = new Padding(0, 4, 0, 0),
                Visible = false,
            };
            qPanel.Controls.Add(_hintLabel);
            qPanel.Controls.Add(_questionLabel);

            // Scrollable options list
            _optionsHost = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                Padding = new Padding(14, 4, 14, 6),
                BackColor = BgOuter,
            };

            // Custom answer row
            _customRow = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 46,
                Padding = new Padding(14, 6, 14, 6),
                BackColor = BgOuter,
            };
            _sendBtn = new Button
            {
                Text = "Gửi",
                Dock = DockStyle.Right,
                Width = 86,
                FlatStyle = FlatStyle.Flat,
                BackColor = InkPrimary,
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
            };
            _sendBtn.FlatAppearance.BorderSize = 0;
            _sendBtn.Click += (_, _) => SubmitCustomOrMulti();

            var inputWrap = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(0, 0, 8, 0),
            };
            _customInput = new TextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9.5f),
                BackColor = Color.White,
                ForeColor = InkPrimary,
                PlaceholderText = "Nhập câu trả lời khác...",
            };
            _customInput.TextChanged += (_, _) => SyncSendButton();
            _customInput.KeyDown += (_, e) =>
            {
                if (e.KeyCode == WinKeys.Enter)
                {
                    e.SuppressKeyPress = true;
                    SubmitCustomOrMulti();
                }
            };
            inputWrap.Controls.Add(_customInput);
            _customRow.Controls.Add(inputWrap);
            _customRow.Controls.Add(_sendBtn);

            // Footer with Back + IDE handoff
            _footer = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 44,
                Padding = new Padding(14, 6, 14, 8),
                BackColor = Color.White,
            };
            _footer.Paint += (_, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawLine(p, 0, 0, _footer.Width, 0);
            };
            _backBtn = new Button
            {
                Text = "← Quay lại",
                Dock = DockStyle.Left,
                Width = 104,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.White,
                ForeColor = InkPrimary,
                Font = new Font("Segoe UI Semibold", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Visible = false,
            };
            _backBtn.FlatAppearance.BorderColor = BdHairline;
            _backBtn.FlatAppearance.MouseOverBackColor = BgHover;
            _backBtn.Click += (_, _) => GoBack();

            _ideBtn = new Button
            {
                Text = "Mở bảng gốc trên IDE",
                Dock = DockStyle.Right,
                Width = 152,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.White,
                ForeColor = InkSecondary,
                Font = new Font("Segoe UI", 8.5f),
                Cursor = Cursors.Hand,
            };
            _ideBtn.FlatAppearance.BorderColor = BdHairline;
            _ideBtn.FlatAppearance.MouseOverBackColor = BgHover;
            _ideBtn.Click += (_, _) => HandOffToIde();

            _footer.Controls.Add(_backBtn);
            _footer.Controls.Add(_ideBtn);

            // Dock order matters in WinForms: Fill first in Controls, Top/Bottom after.
            Controls.Add(_optionsHost);
            Controls.Add(qPanel);
            Controls.Add(_customRow);
            Controls.Add(_footer);
            Controls.Add(_header);

            _countdownTimer = new WinTimer { Interval = 500 };
            _countdownTimer.Tick += (_, _) => UpdateCountdown();

            _hideTimer = new WinTimer { Interval = 140 };
            _hideTimer.Tick += (_, _) =>
            {
                _hideTimer.Stop();
                _countdownTimer.Stop();
                _current = null;
                DisposeOptionControls();
                Hide();
                MemoryTrimmer.RequestTrim(2000);
            };

            KeyDown += OnFormKeyDown;
        }

        private void DisposeOptionControls()
        {
            _optionRows.Clear();
            while (_optionsHost.Controls.Count > 0)
            {
                var c = _optionsHost.Controls[0];
                _optionsHost.Controls.RemoveAt(0);
                c.Dispose();
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                var pref = DwmwcpRound;
                DwmSetWindowAttribute(Handle, DwmwaWindowCornerPreference, ref pref, sizeof(int));
            }
            catch { }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(BdHairline, 1);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_shuttingDown && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        public void CloseForShutdown()
        {
            _shuttingDown = true;
            _countdownTimer.Stop();
            _hideTimer.Stop();
            Close();
        }

        public void ScheduleHideIfCurrent(string id)
        {
            if (_current is null || _current.Id != id) return;
            _hideTimer.Stop();
            _hideTimer.Start();
        }

        public void ShowCard(Approval card)
        {
            _hideTimer.Stop();
            _current = card;
            _multiPicked.Clear();
            _optionRows.Clear();

            var scale = DeviceDpi / 96f;
            var cardWidth = (int)Math.Round(470 * scale);
            var innerWidth = cardWidth - (int)Math.Round(34 * scale);

            var title = card.QuestionTotal > 1
                ? $"Antigravity · Câu {card.QuestionIndex}/{card.QuestionTotal}"
                : "Antigravity · Câu hỏi";
            _titleLabel.Text = title;
            _syncLabel.Location = new Point(_titleLabel.Right + 6, _titleLabel.Top + 1);

            _questionLabel.MaximumSize = new Size(innerWidth, 0);
            _questionLabel.Text = card.Detail;

            if (!string.IsNullOrWhiteSpace(card.Description))
            {
                _hintLabel.MaximumSize = new Size(innerWidth, 0);
                _hintLabel.Text = card.Description;
                _hintLabel.Visible = true;
            }
            else
            {
                _hintLabel.Visible = false;
            }

            // Pre-populate previous answer when revisiting a question via Back.
            var prev = card.PreviousAnswer?.Trim() ?? "";
            var optValues = new HashSet<string>((card.Options ?? []).Select(o => o.Value), StringComparer.OrdinalIgnoreCase);
            var customPrefill = "";
            if (prev.Length > 0)
            {
                if (card.MultiSelect)
                {
                    var extras = new List<string>();
                    foreach (var part in prev.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        var matched = (card.Options ?? []).FirstOrDefault(o =>
                            o.Value.Equals(part, StringComparison.OrdinalIgnoreCase) || o.Label.Equals(part, StringComparison.OrdinalIgnoreCase));
                        if (matched is not null) _multiPicked.Add(matched.Value);
                        else extras.Add(part);
                    }
                    customPrefill = string.Join(", ", extras);
                }
                else if (!optValues.Contains(prev))
                {
                    customPrefill = prev;
                }
            }

            _optionsHost.SuspendLayout();
            DisposeOptionControls();

            var options = card.Options ?? [];
            var optsTotalHeight = 12;
            var rowWidth = innerWidth - (options.Length > 5 ? 20 : 4);
            for (var i = 0; i < options.Length; i++)
            {
                var opt = options[i];
                var idx = i;
                var wasPrevSingle = !card.MultiSelect && prev.Length > 0 &&
                    (opt.Value.Equals(prev, StringComparison.OrdinalIgnoreCase) || opt.Label.Equals(prev, StringComparison.OrdinalIgnoreCase));
                var isMultiPicked = card.MultiSelect && _multiPicked.Contains(opt.Value);

                var row = new Panel
                {
                    Width = rowWidth,
                    Margin = new Padding(0, 0, 0, 6),
                    Padding = new Padding(10, 8, 10, 8),
                    BackColor = isMultiPicked || wasPrevSingle ? BgPicked : BgCard,
                    Cursor = Cursors.Hand,
                };

                var badge = new Label
                {
                    Text = card.MultiSelect ? (isMultiPicked ? "✓" : "") : (idx + 1).ToString(),
                    Size = new Size(22, 22),
                    Location = new Point(10, 9),
                    TextAlign = ContentAlignment.MiddleCenter,
                    Font = new Font("Consolas", 8.5f, FontStyle.Bold),
                    BackColor = isMultiPicked ? InkPrimary : Color.FromArgb(241, 245, 249),
                    ForeColor = isMultiPicked ? Color.White : InkSecondary,
                    Cursor = Cursors.Hand,
                };
                badge.Paint += (_, pe) =>
                {
                    using var p = new Pen(isMultiPicked ? InkPrimary : BdHairline);
                    pe.Graphics.DrawRectangle(p, 0, 0, badge.Width - 1, badge.Height - 1);
                };

                var lbl = new Label
                {
                    AutoSize = true,
                    MaximumSize = new Size(rowWidth - 96, 0),
                    Location = new Point(40, 9),
                    Text = opt.Label,
                    Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold),
                    ForeColor = InkPrimary,
                    BackColor = Color.Transparent,
                    Cursor = Cursors.Hand,
                };

                var tag = new Label
                {
                    AutoSize = true,
                    Text = wasPrevSingle ? "Đã chọn" : "",
                    Font = new Font("Segoe UI", 8f, FontStyle.Bold),
                    ForeColor = AccentGreen,
                    BackColor = Color.Transparent,
                    Visible = wasPrevSingle,
                };

                row.Controls.Add(badge);
                row.Controls.Add(lbl);
                row.Controls.Add(tag);

                var contentH = lbl.PreferredHeight;
                if (!string.IsNullOrWhiteSpace(opt.Description))
                {
                    var desc = new Label
                    {
                        AutoSize = true,
                        MaximumSize = new Size(rowWidth - 52, 0),
                        Location = new Point(40, 10 + lbl.PreferredHeight + 2),
                        Text = opt.Description,
                        Font = new Font("Segoe UI", 8.5f),
                        ForeColor = InkSecondary,
                        BackColor = Color.Transparent,
                        Cursor = Cursors.Hand,
                    };
                    row.Controls.Add(desc);
                    contentH += desc.PreferredHeight + 2;
                    desc.Click += (_, _) => OnOptionClicked(opt);
                }

                row.Height = Math.Max(40, contentH + 18);
                tag.Location = new Point(row.Width - tag.PreferredWidth - 10, 10);

                row.Paint += (_, pe) =>
                {
                    var picked = card.MultiSelect ? _multiPicked.Contains(opt.Value) : wasPrevSingle;
                    using var p = new Pen(picked ? BdActive : BdHairline, 1);
                    pe.Graphics.DrawRectangle(p, 0, 0, row.Width - 1, row.Height - 1);
                };

                void SetHover(bool over)
                {
                    var picked = card.MultiSelect ? _multiPicked.Contains(opt.Value) : wasPrevSingle;
                    row.BackColor = over ? BgHover : (picked ? BgPicked : BgCard);
                }
                row.MouseEnter += (_, _) => SetHover(true);
                row.MouseLeave += (_, _) => SetHover(false);
                row.Click += (_, _) => OnOptionClicked(opt);
                badge.Click += (_, _) => OnOptionClicked(opt);
                lbl.Click += (_, _) => OnOptionClicked(opt);
                tag.Click += (_, _) => OnOptionClicked(opt);

                _optionsHost.Controls.Add(row);
                _optionRows.Add((opt, row, badge, tag));
                optsTotalHeight += row.Height + 6;
            }
            _optionsHost.ResumeLayout();

            _customInput.Text = customPrefill;
            _customRow.Visible = card.Custom || card.MultiSelect;
            _backBtn.Visible = card.CanGoBack;
            SyncSendButton();
            UpdateCountdown();
            _countdownTimer.Start();

            // Compute optimal form height capped cleanly to 72% of screen working area.
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            var qHeight = _questionLabel.PreferredHeight + (_hintLabel.Visible ? _hintLabel.PreferredHeight + 4 : 0) + 22;
            var fixedH = _header.Height + qHeight + (_customRow.Visible ? _customRow.Height : 0) + _footer.Height + 6;
            var maxH = (int)(area.Height * 0.72);
            var desiredH = Math.Clamp(fixedH + optsTotalHeight, 210, maxH);

            Size = new Size(cardWidth, desiredH);
            if (!_userDragged || !Visible)
            {
                Location = new Point(area.Right - Width - 22, area.Bottom - Height - 22);
            }
            else
            {
                // Keep within visible working area if height grew.
                Location = new Point(
                    Math.Clamp(Left, area.Left + 8, Math.Max(area.Left + 8, area.Right - Width - 8)),
                    Math.Clamp(Top, area.Top + 8, Math.Max(area.Top + 8, area.Bottom - Height - 8)));
            }

            if (!Visible)
            {
                ShowWindow(Handle, SwShowNoActivate);
                SetWindowPos(Handle, HwndTopMost, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize);
            }
            Invalidate(true);
        }

        private void OnOptionClicked(ApprovalOption opt)
        {
            var card = _current;
            if (card is null) return;
            if (card.MultiSelect)
            {
                if (!_multiPicked.Add(opt.Value)) _multiPicked.Remove(opt.Value);
                RefreshMultiOptionVisuals();
                SyncSendButton();
                return;
            }
            _approvals.Decide(card.Id, "answer", opt.Value);
        }

        private void RefreshMultiOptionVisuals()
        {
            foreach (var (opt, row, badge, _) in _optionRows)
            {
                var picked = _multiPicked.Contains(opt.Value);
                row.BackColor = picked ? BgPicked : BgCard;
                badge.Text = picked ? "✓" : "";
                badge.BackColor = picked ? InkPrimary : Color.FromArgb(241, 245, 249);
                badge.ForeColor = picked ? Color.White : InkSecondary;
                badge.Invalidate();
                row.Invalidate();
            }
        }

        private void SubmitCustomOrMulti()
        {
            var card = _current;
            if (card is null) return;
            var parts = new List<string>();
            if (card.MultiSelect)
            {
                foreach (var opt in card.Options ?? [])
                {
                    if (_multiPicked.Contains(opt.Value)) parts.Add(opt.Value);
                }
            }
            var extra = _customInput.Text.Trim();
            if (extra.Length > 0) parts.Add(extra);
            if (parts.Count == 0) return;
            _approvals.Decide(card.Id, "answer", string.Join(", ", parts));
        }

        private void GoBack()
        {
            var card = _current;
            if (card is null || !card.CanGoBack) return;
            _approvals.Decide(card.Id, "back");
        }

        private void HandOffToIde()
        {
            var card = _current;
            if (card is null) return;
            _approvals.Decide(card.Id, "skip");
        }

        private void SyncSendButton()
        {
            var card = _current;
            if (card is null) return;
            var hasText = _customInput.Text.Trim().Length > 0;
            if (card.MultiSelect)
            {
                var n = _multiPicked.Count;
                _sendBtn.Text = n > 0 ? $"Gửi ({n})" : "Gửi";
                _sendBtn.Enabled = n > 0 || hasText;
            }
            else
            {
                _sendBtn.Text = "Gửi";
                _sendBtn.Enabled = hasText;
            }
            _sendBtn.BackColor = _sendBtn.Enabled ? InkPrimary : Color.FromArgb(148, 163, 184);
        }

        private void UpdateCountdown()
        {
            var card = _current;
            if (card is null) return;
            var leftMs = Math.Max(0, card.ExpiresAt - _approvals.AgentNow());
            var sec = (int)Math.Ceiling(leftMs / 1000.0);
            _timeLabel.Text = $"{sec / 60}:{sec % 60:00}";
        }

        private void OnFormKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == WinKeys.Escape)
            {
                e.SuppressKeyPress = true;
                Hide();
                return;
            }
            if (_customInput.Focused) return;

            if (e.KeyCode == WinKeys.Back && _current?.CanGoBack == true)
            {
                e.SuppressKeyPress = true;
                GoBack();
                return;
            }
            if (e.KeyCode == WinKeys.Enter && _current?.MultiSelect == true)
            {
                e.SuppressKeyPress = true;
                SubmitCustomOrMulti();
                return;
            }
            var digit = e.KeyCode switch
            {
                >= WinKeys.D1 and <= WinKeys.D9 => e.KeyCode - WinKeys.D1,
                >= WinKeys.NumPad1 and <= WinKeys.NumPad9 => e.KeyCode - WinKeys.NumPad1,
                _ => -1,
            };
            if (digit >= 0 && _current?.Options is { } opts && digit < opts.Length)
            {
                e.SuppressKeyPress = true;
                OnOptionClicked(opts[digit]);
            }
        }
    }
}
#endif
