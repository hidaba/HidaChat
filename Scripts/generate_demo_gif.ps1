# Generates an animated GIF (images/demo.gif) showcasing HidaChat v1.6.18-beta Fluent Dark UI,
# instant 5-platform tab switching (WhatsApp, Telegram, Discord, OpenClaw, Hermes), and hover translation.
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Drawing

$ErrorActionPreference = "Stop"

Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;

public class HidaGifMaker {
    public static void SaveGif(Bitmap[] frames, int[] delaysMs, string outPath) {
        using (var fs = new FileStream(outPath, FileMode.Create))
        using (var bw = new BinaryWriter(fs)) {
            for (int i = 0; i < frames.Length; i++) {
                using (var ms = new MemoryStream()) {
                    frames[i].Save(ms, ImageFormat.Gif);
                    byte[] bytes = ms.ToArray();
                    if (i == 0) {
                        bw.Write(bytes, 0, 13);
                        bool hasGct = (bytes[10] & 0x80) != 0;
                        if (hasGct) {
                            int gctSize = 3 * (1 << ((bytes[10] & 0x07) + 1));
                            bw.Write(bytes, 13, gctSize);
                        }
                        bw.Write(new byte[] { 0x21, 0xFF, 0x0B });
                        bw.Write(System.Text.Encoding.ASCII.GetBytes("NETSCAPE2.0"));
                        bw.Write(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 });
                    }
                    int delayCenti = delaysMs[i] / 10;
                    byte delayLo = (byte)(delayCenti & 0xFF);
                    byte delayHi = (byte)((delayCenti >> 8) & 0xFF);
                    bool gceWritten = false;
                    for (int j = 13; j < bytes.Length - 4; j++) {
                        if (bytes[j] == 0x21 && bytes[j+1] == 0xF9 && bytes[j+2] == 0x04) {
                            bytes[j+4] = delayLo;
                            bytes[j+5] = delayHi;
                            int len = bytes.Length - j;
                            if (bytes[bytes.Length - 1] == 0x3B) len--;
                            bw.Write(bytes, j, len);
                            gceWritten = true;
                            break;
                        }
                    }
                    if (!gceWritten) {
                        bw.Write(new byte[] { 0x21, 0xF9, 0x04, 0x00, delayLo, delayHi, 0x00, 0x00 });
                        for (int j = 13; j < bytes.Length; j++) {
                            if (bytes[j] == 0x2C) {
                                int len = bytes.Length - j;
                                if (bytes[bytes.Length - 1] == 0x3B) len--;
                                bw.Write(bytes, j, len);
                                break;
                            }
                        }
                    }
                }
            }
            bw.Write((byte)0x3B);
        }
    }
}
"@ -ReferencedAssemblies "System.Drawing"

$width = 960
$height = 540
$IconPath = (Resolve-Path "images\icon.png").Path

function New-Brush([string]$hex) {
    return New-Object System.Windows.Media.SolidColorBrush([System.Windows.Media.ColorConverter]::ConvertFromString($hex))
}

function New-SvgIcon([string]$pathData, [string]$hexColor, [double]$size = 13) {
    $path = New-Object System.Windows.Shapes.Path
    $path.Data = [System.Windows.Media.Geometry]::Parse($pathData)
    $path.Fill = New-Brush $hexColor
    $path.Width = $size; $path.Height = $size
    $path.Stretch = [System.Windows.Media.Stretch]::Uniform
    $path.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    return $path
}

$svgWhatsApp = "M12.04 2C6.58 2 2.13 6.45 2.13 11.91C2.13 13.66 2.59 15.36 3.45 16.86L2.05 22L7.3 20.62C8.75 21.41 10.38 21.83 12.04 21.83C17.5 21.83 21.95 17.38 21.95 11.92C21.95 9.27 20.92 6.78 19.05 4.91C17.18 3.03 14.69 2 12.04 2Z"
$svgTelegram = "M9.78 18.65L10.06 14.42L17.74 7.5C18.08 7.19 17.67 7.04 17.22 7.31L7.74 13.3L3.64 12C2.76 11.75 2.75 11.14 3.84 10.7L19.81 4.54C20.54 4.21 21.24 4.72 20.97 5.84L18.25 18.67C18.05 19.6 17.5 19.82 16.73 19.38L12.58 16.32L10.58 18.25C10.36 18.47 10.17 18.65 9.78 18.65Z"
$svgDiscord  = "M19.27 5.33C17.94 4.71 16.5 4.26 15 4a.09.09 0 0 0-.07.03c-.18.33-.39.76-.53 1.09a16.09 16.09 0 0 0-4.8 0c-.14-.34-.35-.76-.54-1.09-.01-.02-.04-.03-.07-.03-1.5.26-2.93.71-4.27 1.33-.01 0-.02.01-.03.02-2.72 4.07-3.47 8.03-3.1 11.95 0 .02.01.04.03.05 1.8 1.32 3.53 2.12 5.24 2.65.03.01.06 0 .07-.02.4-.55.76-1.13 1.07-1.74.02-.04 0-.08-.04-.09-.57-.22-1.11-.48-1.64-.78-.04-.02-.04-.08-.01-.11.11-.08.22-.17.33-.25.02-.02.05-.02.07-.01 3.44 1.57 7.15 1.57 10.55 0 .02-.01.05-.01.07.01.11.09.22.17.33.26.04.03.04.09-.01.11-.52.31-1.07.56-1.64.78-.04.01-.05.06-.04.09.32.61.68 1.19 1.07 1.74.03.01.06.02.09.01 1.72-.53 3.45-1.33 5.25-2.65.02-.01.03-.03.03-.05.44-4.53-.73-8.46-3.1-11.95-.01-.01-.02-.02-.04-.02z"
$svgOpenClaw = "M12,2A2,2 0 0,1 14,4C14,4.74 13.6,5.39 13,5.73V7H14A7,7 0 0,1 21,14H22A1,1 0 0,1 23,15V18A1,1 0 0,1 22,19H21V20A2,2 0 0,1 19,22H5A2,2 0 0,1 3,20V19H2A1,1 0 0,1 1,18V15A1,1 0 0,1 2,14H3A7,7 0 0,1 10,7H11V5.73C10.4,5.39 10,4.74 10,4A2,2 0 0,1 12,2Z"
$svgHermes   = "M12,2A3,3 0 0,0 9,5C9,5.27 9.04,5.53 9.1,5.78C6.67,6.34 5.09,8.5 5,11C3.12,11.36 1.74,12.82 1.3,14.7C0.85,16.63 1.45,18.66 2.87,20.08L3.58,19.37C2.4,18.19 1.9,16.5 2.27,14.92C2.64,13.35 3.82,12.13 5.38,11.83L6,11.71V11C6,8.68 7.5,6.67 9.71,6.13L10.5,5.94L10.15,5.2C10.05,5 10,4.76 10,4.5A2,2 0 0,1 12,2.5A2,2 0 0,1 14,4.5C14,4.76 13.95,5 13.85,5.2L13.5,5.94L14.29,6.13C16.5,6.67 18,8.68 18,11V11.71L18.62,11.83C20.18,12.13 21.36,13.35 21.73,14.92C22.1,16.5 21.6,18.19 20.42,19.37L21.13,20.08C22.55,18.66 23.15,16.63 22.7,14.7C22.26,12.82 20.88,11.36 19,11C18.91,8.5 17.33,6.34 14.9,5.78C14.96,5.53 15,5.27 15,5A3,3 0 0,0 12,2Z"

function Render-DemoFrame {
    param(
        [string]$ActiveTab = "WhatsApp",
        [bool]$ShowHoverBtn = $false,
        [bool]$ShowTranslation = $false,
        [string]$Caption = ""
    )

    $root = New-Object System.Windows.Controls.Grid
    $root.Width = $width; $root.Height = $height
    $root.Background = New-Brush "#0F172A"

    $r0 = New-Object System.Windows.Controls.RowDefinition; $r0.Height = New-Object System.Windows.GridLength(38)
    $r1 = New-Object System.Windows.Controls.RowDefinition; $r1.Height = New-Object System.Windows.GridLength(40)
    $r2 = New-Object System.Windows.Controls.RowDefinition; $r2.Height = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
    [void]$root.RowDefinitions.Add($r0); [void]$root.RowDefinitions.Add($r1); [void]$root.RowDefinitions.Add($r2)

    # Row 0: Fluent Titlebar
    $hdr = New-Object System.Windows.Controls.Border; $hdr.Background = New-Brush "#1E293B"; $hdr.Padding = New-Object System.Windows.Thickness(14, 0, 14, 0)
    [System.Windows.Controls.Grid]::SetRow($hdr, 0); [void]$root.Children.Add($hdr)
    $hg = New-Object System.Windows.Controls.Grid
    $hl = New-Object System.Windows.Controls.StackPanel; $hl.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $hl.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $ic = New-Object System.Windows.Controls.Image; $ic.Source = New-Object System.Windows.Media.Imaging.BitmapImage(New-Object System.Uri($IconPath)); $ic.Width = 18; $ic.Height = 18; $ic.Margin = New-Object System.Windows.Thickness(0, 0, 8, 0)
    $tt = New-Object System.Windows.Controls.TextBlock; $tt.Text = "HidaChat"; $tt.Foreground = New-Brush "#F1F5F9"; $tt.FontSize = 14; $tt.FontWeight = [System.Windows.FontWeights]::SemiBold; $tt.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    [void]$hl.Children.Add($ic); [void]$hl.Children.Add($tt)
    [void]$hg.Children.Add($hl)

    $hr = New-Object System.Windows.Controls.TextBlock; $hr.Text = "v1.6.18-beta   •   winget install hidaba.HidaChat"; $hr.Foreground = New-Brush "#94A3B8"; $hr.FontSize = 11.5; $hr.FontWeight = [System.Windows.FontWeights]::SemiBold
    $hr.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right; $hr.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    [void]$hg.Children.Add($hr)
    $hdr.Child = $hg

    # Row 1: 5-Platform Tab Bar
    $tbar = New-Object System.Windows.Controls.Border; $tbar.Background = New-Brush "#0F172A"; $tbar.BorderBrush = New-Brush "#334155"; $tbar.BorderThickness = New-Object System.Windows.Thickness(0, 1, 0, 1); $tbar.Padding = New-Object System.Windows.Thickness(10, 5, 10, 5)
    [System.Windows.Controls.Grid]::SetRow($tbar, 1); [void]$root.Children.Add($tbar)
    $ts = New-Object System.Windows.Controls.StackPanel; $ts.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $ts.VerticalAlignment = [System.Windows.VerticalAlignment]::Center

    $tabs = @(
        @("WhatsApp", $svgWhatsApp, "#25D366"),
        @("Telegram", $svgTelegram, "#24A1DE"),
        @("Discord",  $svgDiscord,  "#5865F2"),
        @("OpenClaw", $svgOpenClaw, "#FF5722"),
        @("Hermes",   $svgHermes,   "#00B0FF")
    )
    foreach ($tb in $tabs) {
        $act = ($tb[0] -eq $ActiveTab)
        $p = New-Object System.Windows.Controls.Border; $p.CornerRadius = New-Object System.Windows.CornerRadius(12); $p.Padding = New-Object System.Windows.Thickness(11, 4, 11, 4); $p.Margin = New-Object System.Windows.Thickness(0, 0, 6, 0)
        $p.Background = if ($act) { New-Brush "#1E3A5F" } else { [System.Windows.Media.Brushes]::Transparent }
        $sp = New-Object System.Windows.Controls.StackPanel; $sp.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $pi = New-SvgIcon $tb[1] $tb[2] 13; $pi.Margin = New-Object System.Windows.Thickness(0, 0, 6, 0)
        $pl = New-Object System.Windows.Controls.TextBlock; $pl.Text = $tb[0]; $pl.FontSize = 12.5; $pl.FontWeight = [System.Windows.FontWeights]::SemiBold; $pl.Foreground = if ($act) { New-Brush "#60A5FA" } else { New-Brush "#94A3B8" }
        [void]$sp.Children.Add($pi); [void]$sp.Children.Add($pl)
        $p.Child = $sp; [void]$ts.Children.Add($p)
    }
    $tbar.Child = $ts

    # Row 2: Active Platform Workspace
    $body = New-Object System.Windows.Controls.Grid
    [System.Windows.Controls.Grid]::SetRow($body, 2); [void]$root.Children.Add($body)

    $bgColor = switch ($ActiveTab) {
        "WhatsApp" { "#0B141A" }
        "Telegram" { "#0E1621" }
        "Discord"  { "#313338" }
        "OpenClaw" { "#13161F" }
        "Hermes"   { "#0B1622" }
    }
    $accentColor = switch ($ActiveTab) {
        "WhatsApp" { "#25D366" }
        "Telegram" { "#24A1DE" }
        "Discord"  { "#5865F2" }
        "OpenClaw" { "#FF5722" }
        "Hermes"   { "#00B0FF" }
    }
    $body.Background = New-Brush $bgColor

    $stack = New-Object System.Windows.Controls.StackPanel; $stack.Margin = New-Object System.Windows.Thickness(40, 32, 40, 24)
    [void]$body.Children.Add($stack)

    $hdrTitle = switch ($ActiveTab) {
        "WhatsApp" { "WhatsApp Web — Alexander (Berlin)" }
        "Telegram" { "Telegram Web — HidaChat Releases Channel" }
        "Discord"  { "Discord — #general  •  Isolated Multi-Account Session" }
        "OpenClaw" { "OpenClaw AI Gateway — Tailscale Mesh (tsnet :18800)" }
        "Hermes"   { "Hermes Agent Console — Bearer Token Auto-Auth (:18900)" }
    }
    $ht = New-Object System.Windows.Controls.TextBlock; $ht.Text = $hdrTitle; $ht.Foreground = New-Brush $accentColor; $ht.FontSize = 18; $ht.FontWeight = [System.Windows.FontWeights]::Bold; $ht.Margin = New-Object System.Windows.Thickness(0, 0, 0, 18)
    [void]$stack.Children.Add($ht)

    if ($ActiveTab -eq "WhatsApp") {
        $msgRow = New-Object System.Windows.Controls.StackPanel; $msgRow.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $msgRow.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14)
        $b1 = New-Object System.Windows.Controls.Border; $b1.Background = New-Brush "#202C33"; $b1.CornerRadius = New-Object System.Windows.CornerRadius(10); $b1.Padding = New-Object System.Windows.Thickness(14, 10, 14, 10); $b1.MaxWidth = 560
        $b1s = New-Object System.Windows.Controls.StackPanel
        $b1t = New-Object System.Windows.Controls.TextBlock; $b1t.Text = "Guten Morgen! Hast du die neue Version von HidaChat v1.6 schon getestet?"; $b1t.Foreground = New-Brush "#F1F5F9"; $b1t.FontSize = 14; $b1t.TextWrapping = [System.Windows.TextWrapping]::Wrap
        [void]$b1s.Children.Add($b1t)
        if ($ShowTranslation) {
            $tb = New-Object System.Windows.Controls.Border; $tb.Background = New-Brush "#143326"; $tb.BorderBrush = New-Brush "#22C55E"; $tb.BorderThickness = New-Object System.Windows.Thickness(3, 0, 0, 0); $tb.Padding = New-Object System.Windows.Thickness(10, 6, 10, 6); $tb.Margin = New-Object System.Windows.Thickness(0, 8, 0, 0)
            $tbt = New-Object System.Windows.Controls.TextBlock; $tbt.Text = "Translated (DE → EN): Good morning! Have you tested the new HidaChat v1.6 release yet?"; $tbt.Foreground = New-Brush "#86EFAC"; $tbt.FontSize = 13; $tbt.TextWrapping = [System.Windows.TextWrapping]::Wrap
            $tb.Child = $tbt; [void]$b1s.Children.Add($tb)
        }
        $b1.Child = $b1s; [void]$msgRow.Children.Add($b1)
        if ($ShowHoverBtn) {
            $hb = New-Object System.Windows.Controls.Border; $hb.Background = New-Brush "#1E3A5F"; $hb.BorderBrush = New-Brush "#3B82F6"; $hb.BorderThickness = New-Object System.Windows.Thickness(1.5); $hb.CornerRadius = New-Object System.Windows.CornerRadius(14); $hb.Padding = New-Object System.Windows.Thickness(10, 5, 10, 5); $hb.Margin = New-Object System.Windows.Thickness(10, 4, 0, 0); $hb.VerticalAlignment = [System.Windows.VerticalAlignment]::Top
            $hbt = New-Object System.Windows.Controls.TextBlock; $hbt.Text = "Translate"; $hbt.Foreground = New-Brush "#60A5FA"; $hbt.FontSize = 12; $hbt.FontWeight = [System.Windows.FontWeights]::Bold
            $hb.Child = $hbt; [void]$msgRow.Children.Add($hb)
        }
        [void]$stack.Children.Add($msgRow)

        $b2 = New-Object System.Windows.Controls.Border; $b2.Background = New-Brush "#005C4B"; $b2.CornerRadius = New-Object System.Windows.CornerRadius(10); $b2.Padding = New-Object System.Windows.Thickness(14, 10, 14, 10); $b2.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right; $b2.MaxWidth = 520
        $b2t = New-Object System.Windows.Controls.TextBlock; $b2t.Text = "Yes! Zero reload lag across all 5 platforms + winget install support."; $b2t.Foreground = New-Brush "#F1F5F9"; $b2t.FontSize = 14; $b2t.TextWrapping = [System.Windows.TextWrapping]::Wrap
        $b2.Child = $b2t; [void]$stack.Children.Add($b2)
    } else {
        $cards = switch ($ActiveTab) {
            "Telegram" { @("Instant background preloading keeps Telegram Web A/K/Z live in memory.", "Native Badging API integration + Bulk Sender (@username & phone) support.") }
            "Discord"  { @("Isolated WebView2 profile in data/webview/ with persistent login & deep-link support.", "Mention & unread tracking routed to native Windows 11 notifications without duplicates.") }
            "OpenClaw" { @("Connected via built-in portable Tailscale mesh daemon (tsnetd.exe) on 127.0.0.1:18800.", "Deterministic proxy port keeps Ed25519 device identity permanent across restarts.") }
            "Hermes"   { @("Automatic Authorization: Bearer <token> header injection for single-sign-on.", "Switch seamlessly between messaging apps and autonomous AI agent workflows.") }
        }
        foreach ($c in $cards) {
            $cb = New-Object System.Windows.Controls.Border; $cb.Background = New-Brush "#1E293B"; $cb.BorderBrush = New-Brush $accentColor; $cb.BorderThickness = New-Object System.Windows.Thickness(3, 0, 0, 0); $cb.CornerRadius = New-Object System.Windows.CornerRadius(8); $cb.Padding = New-Object System.Windows.Thickness(16, 14, 16, 14); $cb.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14)
            $ct = New-Object System.Windows.Controls.TextBlock; $ct.Text = $c; $ct.Foreground = New-Brush "#F1F5F9"; $ct.FontSize = 14.5; $ct.TextWrapping = [System.Windows.TextWrapping]::Wrap
            $cb.Child = $ct; [void]$stack.Children.Add($cb)
        }
    }

    # Bottom caption pill
    if ($Caption) {
        $cap = New-Object System.Windows.Controls.Border
        $cap.Background = New-Brush "#E61E293B"; $cap.BorderBrush = New-Brush "#3B82F6"; $cap.BorderThickness = New-Object System.Windows.Thickness(1)
        $cap.CornerRadius = New-Object System.Windows.CornerRadius(16); $cap.Padding = New-Object System.Windows.Thickness(18, 8, 18, 8)
        $cap.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $cap.VerticalAlignment = [System.Windows.VerticalAlignment]::Bottom
        $cap.Margin = New-Object System.Windows.Thickness(0, 0, 0, 20)
        $capT = New-Object System.Windows.Controls.TextBlock; $capT.Text = $Caption; $capT.Foreground = New-Brush "#F8FAFC"; $capT.FontSize = 13.5; $capT.FontWeight = [System.Windows.FontWeights]::SemiBold
        $cap.Child = $capT
        [void]$body.Children.Add($cap)
    }

    $size = New-Object System.Windows.Size($width, $height)
    $root.Measure($size)
    $root.Arrange((New-Object System.Windows.Rect(0, 0, $width, $height)))
    $root.UpdateLayout()

    $rtb = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($width, $height, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($root)

    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $ms = New-Object System.IO.MemoryStream
    $enc.Save($ms)
    $ms.Position = 0
    return New-Object System.Drawing.Bitmap($ms)
}

$frames = @(
    (Render-DemoFrame -ActiveTab "WhatsApp" -ShowHoverBtn $false -ShowTranslation $false -Caption "1. Multi-Account Fluent Dark UI — 5 Platforms in One Portable Window"),
    (Render-DemoFrame -ActiveTab "WhatsApp" -ShowHoverBtn $true  -ShowTranslation $false -Caption "2. Hover any incoming message to reveal the instant Translate button"),
    (Render-DemoFrame -ActiveTab "WhatsApp" -ShowHoverBtn $true  -ShowTranslation $true  -Caption "3. Built-in inline message translation — zero external browser extensions"),
    (Render-DemoFrame -ActiveTab "Telegram" -Caption "4. Instant zero-lag tab switching to Telegram Web (preloaded in background)"),
    (Render-DemoFrame -ActiveTab "Discord"  -Caption "5. Isolated Discord Web sessions with native Windows toast notifications"),
    (Render-DemoFrame -ActiveTab "OpenClaw" -Caption "6. OpenClaw Autonomous AI Agent Gateway via built-in Tailscale tsnet"),
    (Render-DemoFrame -ActiveTab "Hermes"   -Caption "7. Hermes Agent Web Console with automatic Bearer token authentication")
)
$delays = @(1800, 1400, 2400, 1800, 1800, 1800, 2000)

$outPath = Join-Path (Get-Location) "images\demo.gif"
[HidaGifMaker]::SaveGif($frames, $delays, $outPath)
foreach ($f in $frames) { $f.Dispose() }

Write-Host "Animated demo GIF generated successfully: $outPath"
