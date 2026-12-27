# Generates up-to-date, high-DPI screenshots of HidaChat v1.6.18-beta (Fluent Design System)
# for GitHub README documentation using WPF RenderTargetBitmap.
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

$ErrorActionPreference = "Stop"

$AppVersion = "v1.6.18-beta"
$IconPath = (Resolve-Path "images\icon.png").Path

function New-Brush([string]$hex) {
    return New-Object System.Windows.Media.SolidColorBrush([System.Windows.Media.ColorConverter]::ConvertFromString($hex))
}

function New-SvgIcon([string]$pathData, [string]$hexColor, [double]$size = 15) {
    $path = New-Object System.Windows.Shapes.Path
    $path.Data = [System.Windows.Media.Geometry]::Parse($pathData)
    $path.Fill = New-Brush $hexColor
    $path.Width = $size
    $path.Height = $size
    $path.Stretch = [System.Windows.Media.Stretch]::Uniform
    $path.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $path.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center
    return $path
}

function Save-VisualToPng([System.Windows.FrameworkElement]$element, [int]$width, [int]$height, [string]$outFile) {
    $element.Width = $width
    $element.Height = $height
    $size = New-Object System.Windows.Size($width, $height)
    $element.Measure($size)
    $element.Arrange((New-Object System.Windows.Rect(0, 0, $width, $height)))
    $element.UpdateLayout()

    $rtb = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($width, $height, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($element)

    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $fs = New-Object System.IO.FileStream($outFile, [System.IO.FileMode]::Create)
    $enc.Save($fs)
    $fs.Close()
    Write-Host "Saved $outFile (${width}x${height})"
}

# Exact platform SVG paths from PlatformDefinition.vb
$svgWhatsApp = "M12.04 2C6.58 2 2.13 6.45 2.13 11.91C2.13 13.66 2.59 15.36 3.45 16.86L2.05 22L7.3 20.62C8.75 21.41 10.38 21.83 12.04 21.83C17.5 21.83 21.95 17.38 21.95 11.92C21.95 9.27 20.92 6.78 19.05 4.91C17.18 3.03 14.69 2 12.04 2M12.05 3.67C14.25 3.67 16.31 4.53 17.87 6.09C19.42 7.65 20.28 9.72 20.28 11.92C20.28 16.46 16.58 20.15 12.04 20.15C10.56 20.15 9.11 19.76 7.85 19L7.55 18.83L4.43 19.65L5.26 16.61L5.06 16.29C4.24 15 3.8 13.47 3.8 11.91C3.81 7.37 7.5 3.67 12.05 3.67Z"
$svgTelegram = "M9.78 18.65L10.06 14.42L17.74 7.5C18.08 7.19 17.67 7.04 17.22 7.31L7.74 13.3L3.64 12C2.76 11.75 2.75 11.14 3.84 10.7L19.81 4.54C20.54 4.21 21.24 4.72 20.97 5.84L18.25 18.67C18.05 19.6 17.5 19.82 16.73 19.38L12.58 16.32L10.58 18.25C10.36 18.47 10.17 18.65 9.78 18.65Z"
$svgDiscord  = "M19.27 5.33C17.94 4.71 16.5 4.26 15 4a.09.09 0 0 0-.07.03c-.18.33-.39.76-.53 1.09a16.09 16.09 0 0 0-4.8 0c-.14-.34-.35-.76-.54-1.09-.01-.02-.04-.03-.07-.03-1.5.26-2.93.71-4.27 1.33-.01 0-.02.01-.03.02-2.72 4.07-3.47 8.03-3.1 11.95 0 .02.01.04.03.05 1.8 1.32 3.53 2.12 5.24 2.65.03.01.06 0 .07-.02.4-.55.76-1.13 1.07-1.74.02-.04 0-.08-.04-.09-.57-.22-1.11-.48-1.64-.78-.04-.02-.04-.08-.01-.11.11-.08.22-.17.33-.25.02-.02.05-.02.07-.01 3.44 1.57 7.15 1.57 10.55 0 .02-.01.05-.01.07.01.11.09.22.17.33.26.04.03.04.09-.01.11-.52.31-1.07.56-1.64.78-.04.01-.05.06-.04.09.32.61.68 1.19 1.07 1.74.03.01.06.02.09.01 1.72-.53 3.45-1.33 5.25-2.65.02-.01.03-.03.03-.05.44-4.53-.73-8.46-3.1-11.95-.01-.01-.02-.02-.04-.02zM8.52 14.91c-1.03 0-1.89-.95-1.89-2.12s.84-2.12 1.89-2.12c1.06 0 1.9.96 1.89 2.12 0 1.17-.84 2.12-1.89 2.12zm6.97 0c-1.03 0-1.89-.95-1.89-2.12s.84-2.12 1.89-2.12c1.06 0 1.9.96 1.89 2.12 0 1.17-.83 2.12-1.89 2.12z"
$svgOpenClaw = "M12,2A2,2 0 0,1 14,4C14,4.74 13.6,5.39 13,5.73V7H14A7,7 0 0,1 21,14H22A1,1 0 0,1 23,15V18A1,1 0 0,1 22,19H21V20A2,2 0 0,1 19,22H5A2,2 0 0,1 3,20V19H2A1,1 0 0,1 1,18V15A1,1 0 0,1 2,14H3A7,7 0 0,1 10,7H11V5.73C10.4,5.39 10,4.74 10,4A2,2 0 0,1 12,2M7.5,13A2.5,2.5 0 0,0 5,15.5A2.5,2.5 0 0,0 7.5,18A2.5,2.5 0 0,0 10,15.5A2.5,2.5 0 0,0 7.5,13M16.5,13A2.5,2.5 0 0,0 14,15.5A2.5,2.5 0 0,0 16.5,18A2.5,2.5 0 0,0 19,15.5A2.5,2.5 0 0,0 16.5,13Z"
$svgHermes   = "M12,2A3,3 0 0,0 9,5C9,5.27 9.04,5.53 9.1,5.78C6.67,6.34 5.09,8.5 5,11C3.12,11.36 1.74,12.82 1.3,14.7C0.85,16.63 1.45,18.66 2.87,20.08L3.58,19.37C2.4,18.19 1.9,16.5 2.27,14.92C2.64,13.35 3.82,12.13 5.38,11.83L6,11.71V11C6,8.68 7.5,6.67 9.71,6.13L10.5,5.94L10.15,5.2C10.05,5 10,4.76 10,4.5A2,2 0 0,1 12,2.5A2,2 0 0,1 14,4.5C14,4.76 13.95,5 13.85,5.2L13.5,5.94L14.29,6.13C16.5,6.67 18,8.68 18,11V11.71L18.62,11.83C20.18,12.13 21.36,13.35 21.73,14.92C22.1,16.5 21.6,18.19 20.42,19.37L21.13,20.08C22.55,18.66 23.15,16.63 22.7,14.7C22.26,12.82 20.88,11.36 19,11C18.91,8.5 17.33,6.34 14.9,5.78C14.96,5.53 15,5.27 15,5A3,3 0 0,0 12,2M12,7A5,5 0 0,1 17,12V14A5,5 0 0,1 12,19A5,5 0 0,1 7,14V12A5,5 0 0,1 12,7Z"

# Exact titlebar action SVG paths from MainWindow.xaml
$svgBulk     = "M14,2H6A2,2 0 0,0 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2M15.8,20H14L12,16.6L10,20H8.2L11.1,15.5L8.4,11H10.2L12,14.4L13.8,11H15.6L12.9,15.5L15.8,20M13,9V3.5L18.5,9H13Z"
$svgDnd      = "M20,18.69L5.31,4L4.27,5.04L6.4,7.17C6.14,7.74 6,8.35 6,9V14L4,16V17H16.23L18.96,19.73L20,18.69M12,22A2,2 0 0,0 14,20H10A2,2 0 0,0 12,22M9.04,9.81L14,14.77V9A2,2 0 0,0 12,7A2,2 0 0,0 10.22,7.78L9.04,9.81M12,2A2,2 0 0,0 10,4A2,2 0 0,0 10.05,4.42L13.58,7.95C13.85,7.39 14,6.72 14,6A2,2 0 0,0 12,2Z"
$svgSound    = "M3,9V15H7L12,20V4L7,9H3M16.5,12C16.5,10.23 15.48,8.71 14,7.97V16.02C15.48,15.28 16.5,13.76 16.5,12M14,3.23V5.29C16.89,6.15 19,8.83 19,12C19,15.17 16.89,17.85 14,18.71V20.77C18.01,19.86 21,16.28 21,12C21,7.72 18.01,4.14 14,3.23Z"
$svgLink     = "M3.9,12C3.9,10.29 5.29,8.9 7,8.9H11V7H7A5,5 0 0,0 2,12A5,5 0 0,0 7,17H11V15.1H7C5.29,15.1 3.9,13.71 3.9,12M8,13H16V11H8V13M17,7H13V8.9H17C18.71,8.9 20.1,10.29 20.1,12C20.1,13.71 18.71,15.1 17,15.1H13V17H17A5,5 0 0,0 22,12A5,5 0 0,0 17,7Z"
$svgReload   = "M17.65,6.35C16.2,4.9 14.21,4 12,4A8,8 0 0,0 4,12A8,8 0 0,0 12,20C15.73,20 18.84,17.45 19.73,14H17.65C16.83,16.33 14.61,18 12,18A6,6 0 0,1 6,12A6,6 0 0,1 12,6C13.66,6 15.14,6.69 16.22,7.78L13,11H20V4L17.65,6.35Z"
$svgInfo     = "M12,2C6.48,2 2,6.48 2,12C2,17.52 6.48,22 12,22C17.52,22 22,17.52 22,12C22,6.48 17.52,2 12,2ZM13,17H11V11H13V17ZM13,9H11V7H13V9Z"
$svgSettings = "M19.14,12.94c0.04-0.3,0.06-0.61,0.06-0.94c0-0.32-0.02-0.64-0.07-0.94l2.03-1.58c0.18-0.14,0.23-0.41,0.12-0.61 l-1.92-3.32c-0.12-0.22-0.37-0.29-0.59-0.22l-2.39,0.96c-0.5-0.38-1.03-0.7-1.62-0.94L14.4,2.81c-0.04-0.24-0.24-0.41-0.48-0.41 h-3.84c-0.24,0-0.43,0.17-0.47,0.41L9.25,5.35C8.66,5.59,8.12,5.92,7.63,6.29L5.24,5.33c-0.22-0.08-0.47,0-0.59,0.22L2.74,8.87 c-0.12,0.21-0.08,0.47,0.12,0.61l2.03,1.58C4.84,11.36,4.8,11.69,4.8,12c0,0.31,0.02,0.64,0.07,0.94l-2.03,1.58 c-0.18,0.14-0.23,0.41-0.12,0.61l1.92,3.32c0.12,0.22,0.37,0.29,0.59,0.22l2.39-0.96c0.5,0.38,1.03,0.7,1.62,0.94l0.36,2.54 c0.05,0.24,0.24,0.41,0.48,0.41h3.84c0.24,0,0.44-0.17,0.47-0.41l0.36-2.54c0.59-0.24,1.13-0.56,1.62-0.94l2.39,0.96 c0.22,0.08,0.47,0,0.59-0.22l1.92-3.32c0.12-0.21,0.07-0.47-0.12-0.61L19.14,12.94z M12,15.6c-1.98,0-3.6-1.62-3.6-3.6 s1.62-3.6,3.6-3.6s3.6,1.62,3.6,3.6S13.98,15.6,12,15.6z"
$svgGlobe    = "M12,2C6.48,2 2,6.48 2,12C2,17.52 6.48,22 12,22C17.52,22 22,17.52 22,12C22,6.48 17.52,2 12,2M11,19.93C7.05,19.44 4,16.08 4,12C4,11.38 4.08,10.79 4.21,10.21L9,15V16A2,2 0 0,0 11,18V19.93M17.9,17.39C17.64,16.58 16.9,16 16,16H15V13A1,1 0 0,0 14,12H8V10H10A1,1 0 0,0 11,9V7H13A2,2 0 0,0 15,5V4.59C17.93,5.78 20,8.65 20,12C20,14.08 19.2,15.97 17.9,17.39Z"

function Get-Theme([bool]$isDark) {
    if ($isDark) {
        return @{
            AppBg = "#0F172A"; Surface = "#1E293B"; SurfaceElev = "#273549"; Hover = "#334155"
            Border = "#334155"; BorderStrong = "#475569"
            TextPri = "#F1F5F9"; TextSec = "#94A3B8"; TextMuted = "#64748B"
            Accent = "#3B82F6"; AccentSubtle = "#1E3A5F"
            Success = "#22C55E"; SuccessSubtle = "#143326"
            Warning = "#F59E0B"; WarningSubtle = "#3A2A15"
            WaBg = "#0B141A"; WaSide = "#111B21"; WaHdr = "#202C33"; WaIn = "#202C33"; WaOut = "#005C4B"; WaInput = "#2A3942"
        }
    } else {
        return @{
            AppBg = "#F8FAFC"; Surface = "#FFFFFF"; SurfaceElev = "#F1F5F9"; Hover = "#E2E8F0"
            Border = "#E2E8F0"; BorderStrong = "#CBD5E1"
            TextPri = "#0F172A"; TextSec = "#475569"; TextMuted = "#64748B"
            Accent = "#2563EB"; AccentSubtle = "#EFF6FF"
            Success = "#16A34A"; SuccessSubtle = "#DCFCE7"
            Warning = "#D97706"; WarningSubtle = "#FEF3C7"
            WaBg = "#EFEAE2"; WaSide = "#FFFFFF"; WaHdr = "#F0F2F5"; WaIn = "#FFFFFF"; WaOut = "#D9FDD3"; WaInput = "#FFFFFF"
        }
    }
}

function Build-MainWindowShell([bool]$isDark, [string]$activeTabName, [System.Windows.UIElement]$contentElement, [bool]$showOnline = $true) {
    $t = Get-Theme $isDark

    $winBorder = New-Object System.Windows.Controls.Border
    $winBorder.Background = New-Brush $t.AppBg
    $winBorder.BorderBrush = New-Brush $t.BorderStrong
    $winBorder.BorderThickness = New-Object System.Windows.Thickness(1)
    $winBorder.CornerRadius = New-Object System.Windows.CornerRadius(10)
    $winBorder.ClipToBounds = $true

    $root = New-Object System.Windows.Controls.Grid
    $r0 = New-Object System.Windows.Controls.RowDefinition; $r0.Height = New-Object System.Windows.GridLength(45)
    $r1 = New-Object System.Windows.Controls.RowDefinition; $r1.Height = New-Object System.Windows.GridLength(44)
    $r2 = New-Object System.Windows.Controls.RowDefinition; $r2.Height = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
    [void]$root.RowDefinitions.Add($r0)
    [void]$root.RowDefinitions.Add($r1)
    [void]$root.RowDefinitions.Add($r2)

    # Row 0: Fluent Titlebar
    $titleBar = New-Object System.Windows.Controls.Border
    $titleBar.Background = New-Brush $t.Surface
    $titleBar.Padding = New-Object System.Windows.Thickness(15, 0, 12, 0)
    [System.Windows.Controls.Grid]::SetRow($titleBar, 0)
    [void]$root.Children.Add($titleBar)

    $tbGrid = New-Object System.Windows.Controls.Grid
    $tbLeft = New-Object System.Windows.Controls.StackPanel; $tbLeft.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $tbLeft.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $appIcon = New-Object System.Windows.Controls.Image
    $appIcon.Source = New-Object System.Windows.Media.Imaging.BitmapImage(New-Object System.Uri($IconPath))
    $appIcon.Width = 20; $appIcon.Height = 20; $appIcon.Margin = New-Object System.Windows.Thickness(0, 0, 10, 0)
    $appTitle = New-Object System.Windows.Controls.TextBlock; $appTitle.Text = "HidaChat"; $appTitle.Foreground = New-Brush $t.TextPri; $appTitle.FontSize = 15; $appTitle.FontWeight = [System.Windows.FontWeights]::SemiBold; $appTitle.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    [void]$tbLeft.Children.Add($appIcon); [void]$tbLeft.Children.Add($appTitle)

    if ($showOnline) {
        $onlinePill = New-Object System.Windows.Controls.Border
        $onlinePill.Background = New-Brush $t.SuccessSubtle; $onlinePill.CornerRadius = New-Object System.Windows.CornerRadius(10)
        $onlinePill.Padding = New-Object System.Windows.Thickness(8, 3, 8, 3); $onlinePill.Margin = New-Object System.Windows.Thickness(12, 0, 0, 0)
        $onlinePill.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $opStack = New-Object System.Windows.Controls.StackPanel; $opStack.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $dot = New-Object System.Windows.Shapes.Ellipse; $dot.Width = 7; $dot.Height = 7; $dot.Fill = New-Brush $t.Success; $dot.Margin = New-Object System.Windows.Thickness(0, 0, 6, 0); $dot.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $ot = New-Object System.Windows.Controls.TextBlock; $ot.Text = "online"; $ot.Foreground = New-Brush $t.Success; $ot.FontSize = 11; $ot.FontWeight = [System.Windows.FontWeights]::SemiBold
        [void]$opStack.Children.Add($dot); [void]$opStack.Children.Add($ot)
        $onlinePill.Child = $opStack
        [void]$tbLeft.Children.Add($onlinePill)
    }
    [void]$tbGrid.Children.Add($tbLeft)

    # Right toolbar icons
    $tbRight = New-Object System.Windows.Controls.StackPanel
    $tbRight.Orientation = [System.Windows.Controls.Orientation]::Horizontal
    $tbRight.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
    $tbRight.VerticalAlignment = [System.Windows.VerticalAlignment]::Center

    $verTxt = New-Object System.Windows.Controls.TextBlock
    $verTxt.Text = $AppVersion; $verTxt.Foreground = New-Brush $t.TextMuted; $verTxt.FontSize = 12; $verTxt.FontWeight = [System.Windows.FontWeights]::SemiBold
    $verTxt.VerticalAlignment = [System.Windows.VerticalAlignment]::Center; $verTxt.Margin = New-Object System.Windows.Thickness(0, 0, 12, 0)
    [void]$tbRight.Children.Add($verTxt)

    $actionIcons = @(
        @($svgBulk, $t.Accent),
        @($svgDnd, $t.TextSec),
        @($svgSound, $t.TextSec),
        @($svgLink, $t.TextSec),
        @($svgReload, $t.TextSec),
        @($svgInfo, $t.TextSec),
        @($svgSettings, $t.TextSec)
    )
    foreach ($ai in $actionIcons) {
        $btn = New-Object System.Windows.Controls.Border; $btn.Width = 30; $btn.Height = 30; $btn.Margin = New-Object System.Windows.Thickness(0, 0, 3, 0)
        $btn.Child = New-SvgIcon $ai[0] $ai[1] 15
        [void]$tbRight.Children.Add($btn)
    }
    $sep = New-Object System.Windows.Controls.Border; $sep.Width = 10
    [void]$tbRight.Children.Add($sep)
    foreach ($wc in @("—", "□", "✕")) {
        $wb = New-Object System.Windows.Controls.TextBlock; $wb.Text = $wc; $wb.Foreground = New-Brush $t.TextSec; $wb.FontSize = 12; $wb.FontWeight = [System.Windows.FontWeights]::Bold
        $wb.Width = 26; $wb.TextAlignment = [System.Windows.TextAlignment]::Center; $wb.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        [void]$tbRight.Children.Add($wb)
    }
    [void]$tbGrid.Children.Add($tbRight)
    $titleBar.Child = $tbGrid

    # Row 1: Horizontal Account Tab Bar (5 platforms)
    $tabBar = New-Object System.Windows.Controls.Border
    $tabBar.Background = New-Brush $t.AppBg
    $tabBar.BorderBrush = New-Brush $t.Border
    $tabBar.BorderThickness = New-Object System.Windows.Thickness(0, 1, 0, 1)
    $tabBar.Padding = New-Object System.Windows.Thickness(12, 6, 12, 6)
    [System.Windows.Controls.Grid]::SetRow($tabBar, 1)
    [void]$root.Children.Add($tabBar)

    $tabStack = New-Object System.Windows.Controls.StackPanel
    $tabStack.Orientation = [System.Windows.Controls.Orientation]::Horizontal
    $tabStack.VerticalAlignment = [System.Windows.VerticalAlignment]::Center

    $tabs = @(
        @("WhatsApp Work", $svgWhatsApp, "#25D366", 0),
        @("Telegram",      $svgTelegram, "#24A1DE", 3),
        @("Discord",       $svgDiscord,  "#5865F2", 2),
        @("OpenClaw",      $svgOpenClaw, "#FF5722", 0),
        @("Hermes Agent",  $svgHermes,   "#00B0FF", 0)
    )
    foreach ($tb in $tabs) {
        $isAct = ($tb[0] -eq $activeTabName)
        $pill = New-Object System.Windows.Controls.Border
        $pill.CornerRadius = New-Object System.Windows.CornerRadius(14)
        $pill.Padding = New-Object System.Windows.Thickness(12, 5, 12, 5)
        $pill.Margin = New-Object System.Windows.Thickness(0, 0, 8, 0)
        $pill.Background = if ($isAct) { New-Brush $t.AccentSubtle } else { [System.Windows.Media.Brushes]::Transparent }

        $sp = New-Object System.Windows.Controls.StackPanel; $sp.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $sp.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $ic = New-SvgIcon $tb[1] $tb[2] 14; $ic.Margin = New-Object System.Windows.Thickness(0, 0, 6, 0)
        $lbl = New-Object System.Windows.Controls.TextBlock; $lbl.Text = $tb[0]; $lbl.FontSize = 13; $lbl.FontWeight = [System.Windows.FontWeights]::SemiBold; $lbl.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $lbl.Foreground = if ($isAct) { New-Brush $t.Accent } else { New-Brush $t.TextSec }
        [void]$sp.Children.Add($ic); [void]$sp.Children.Add($lbl)

        if ($tb[3] -gt 0 -and -not $isAct) {
            $badge = New-Object System.Windows.Controls.Border
            $badge.Background = New-Brush $t.Accent; $badge.CornerRadius = New-Object System.Windows.CornerRadius(8)
            $badge.Padding = New-Object System.Windows.Thickness(6, 1, 6, 1); $badge.Margin = New-Object System.Windows.Thickness(6, 0, 0, 0)
            $bt = New-Object System.Windows.Controls.TextBlock; $bt.Text = "$($tb[3])"; $bt.Foreground = [System.Windows.Media.Brushes]::White; $bt.FontSize = 10.5; $bt.FontWeight = [System.Windows.FontWeights]::Bold
            $badge.Child = $bt
            [void]$sp.Children.Add($badge)
        }
        $pill.Child = $sp
        [void]$tabStack.Children.Add($pill)
    }

    # Add Account '+' button
    $plusBtn = New-Object System.Windows.Controls.Border
    $plusBtn.Width = 28; $plusBtn.Height = 28; $plusBtn.CornerRadius = New-Object System.Windows.CornerRadius(14)
    $plusBtn.Background = New-Brush $t.SurfaceElev
    $pt = New-Object System.Windows.Controls.TextBlock; $pt.Text = "+"; $pt.Foreground = New-Brush $t.TextSec; $pt.FontSize = 15; $pt.FontWeight = [System.Windows.FontWeights]::Bold
    $pt.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $pt.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $plusBtn.Child = $pt
    [void]$tabStack.Children.Add($plusBtn)
    $tabBar.Child = $tabStack

    # Row 2: Body
    [System.Windows.Controls.Grid]::SetRow($contentElement, 2)
    [void]$root.Children.Add($contentElement)

    $winBorder.Child = $root
    return $winBorder
}

function Build-WhatsAppChatBody([bool]$isDark, [bool]$showTranslation = $false) {
    $t = Get-Theme $isDark
    $body = New-Object System.Windows.Controls.Grid
    $c0 = New-Object System.Windows.Controls.ColumnDefinition; $c0.Width = New-Object System.Windows.GridLength(330)
    $c1 = New-Object System.Windows.Controls.ColumnDefinition; $c1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
    [void]$body.ColumnDefinitions.Add($c0)
    [void]$body.ColumnDefinitions.Add($c1)

    # Left Chat List
    $sidebar = New-Object System.Windows.Controls.Border
    $sidebar.Background = New-Brush $t.WaSide
    $sidebar.BorderBrush = New-Brush $t.Border
    $sidebar.BorderThickness = New-Object System.Windows.Thickness(0, 0, 1, 0)
    [System.Windows.Controls.Grid]::SetColumn($sidebar, 0)
    [void]$body.Children.Add($sidebar)

    $sideStack = New-Object System.Windows.Controls.StackPanel
    $sidebar.Child = $sideStack

    # Search bar
    $searchWrap = New-Object System.Windows.Controls.Border; $searchWrap.Padding = New-Object System.Windows.Thickness(12, 12, 12, 10)
    $searchBox = New-Object System.Windows.Controls.Border; $searchBox.Background = New-Brush $t.WaHdr; $searchBox.CornerRadius = New-Object System.Windows.CornerRadius(8); $searchBox.Padding = New-Object System.Windows.Thickness(12, 8, 12, 8)
    $searchTxt = New-Object System.Windows.Controls.TextBlock; $searchTxt.Text = "Search or start new chat"; $searchTxt.Foreground = New-Brush $t.TextMuted; $searchTxt.FontSize = 13
    $searchBox.Child = $searchTxt
    $searchWrap.Child = $searchBox
    [void]$sideStack.Children.Add($searchWrap)

    $chats = @(
        @("Engineering Team",   "ET", "#25D366", "Marco: v1.6.18-beta tests passed!", "11:24", $true, 0),
        @("Alexander (Berlin)", "AB", "#38BDF8", "Guten Morgen! Hast du das Release...", "11:18", $false, 1),
        @("Design & UX",        "DU", "#A855F7", "Fluent Dark & Light tokens synced", "10:42", $false, 0),
        @("Client Support",     "CS", "#F59E0B", "Winget package verified on Win11", "09:55", $false, 2),
        @("Sofia Rossi",        "SR", "#EC4899", "Perfetto, grazie mille!", "Yesterday", $false, 0),
        @("Release Ops",        "RO", "#14B8A6", "SHA-256 checksum confirmed", "Yesterday", $false, 0)
    )
    if ($showTranslation) {
        $chats[0][5] = $false
        $chats[1][5] = $true
        $chats[1][6] = 0
    }

    foreach ($ch in $chats) {
        $row = New-Object System.Windows.Controls.Border
        $row.Background = if ($ch[5]) { New-Brush $t.WaHdr } else { [System.Windows.Media.Brushes]::Transparent }
        $row.Padding = New-Object System.Windows.Thickness(14, 11, 14, 11)
        $row.BorderBrush = New-Brush $t.Border; $row.BorderThickness = New-Object System.Windows.Thickness(0, 0, 0, 0.5)

        $rg = New-Object System.Windows.Controls.Grid
        $rc0 = New-Object System.Windows.Controls.ColumnDefinition; $rc0.Width = New-Object System.Windows.GridLength(52)
        $rc1 = New-Object System.Windows.Controls.ColumnDefinition; $rc1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
        [void]$rg.ColumnDefinitions.Add($rc0); [void]$rg.ColumnDefinitions.Add($rc1)

        $av = New-Object System.Windows.Controls.Border; $av.Width = 40; $av.Height = 40; $av.CornerRadius = New-Object System.Windows.CornerRadius(20); $av.Background = New-Brush $ch[2]; $av.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Left
        $avt = New-Object System.Windows.Controls.TextBlock; $avt.Text = $ch[1]; $avt.Foreground = [System.Windows.Media.Brushes]::White; $avt.FontWeight = [System.Windows.FontWeights]::Bold; $avt.FontSize = 13; $avt.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $avt.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $av.Child = $avt
        [System.Windows.Controls.Grid]::SetColumn($av, 0); [void]$rg.Children.Add($av)

        $info = New-Object System.Windows.Controls.StackPanel; $info.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        [System.Windows.Controls.Grid]::SetColumn($info, 1)
        $topLine = New-Object System.Windows.Controls.Grid
        $nm = New-Object System.Windows.Controls.TextBlock; $nm.Text = $ch[0]; $nm.Foreground = New-Brush $t.TextPri; $nm.FontSize = 13.5; $nm.FontWeight = [System.Windows.FontWeights]::SemiBold
        $tm = New-Object System.Windows.Controls.TextBlock; $tm.Text = $ch[4]; $tm.Foreground = New-Brush $t.TextMuted; $tm.FontSize = 11; $tm.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
        [void]$topLine.Children.Add($nm); [void]$topLine.Children.Add($tm)
        [void]$info.Children.Add($topLine)

        $botLine = New-Object System.Windows.Controls.Grid; $botLine.Margin = New-Object System.Windows.Thickness(0, 3, 0, 0)
        $pv = New-Object System.Windows.Controls.TextBlock; $pv.Text = $ch[3]; $pv.Foreground = New-Brush $t.TextSec; $pv.FontSize = 12; $pv.TextTrimming = [System.Windows.TextTrimming]::CharacterEllipsis; $pv.Margin = New-Object System.Windows.Thickness(0, 0, 26, 0)
        [void]$botLine.Children.Add($pv)
        if ($ch[6] -gt 0) {
            $ub = New-Object System.Windows.Controls.Border; $ub.Background = New-Brush "#25D366"; $ub.CornerRadius = New-Object System.Windows.CornerRadius(9); $ub.Padding = New-Object System.Windows.Thickness(6, 1, 6, 1); $ub.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
            $ut = New-Object System.Windows.Controls.TextBlock; $ut.Text = "$($ch[6])"; $ut.Foreground = New-Brush "#0B141A"; $ut.FontSize = 10.5; $ut.FontWeight = [System.Windows.FontWeights]::Bold
            $ub.Child = $ut
            [void]$botLine.Children.Add($ub)
        }
        [void]$info.Children.Add($botLine)
        [void]$rg.Children.Add($info)
        $row.Child = $rg
        [void]$sideStack.Children.Add($row)
    }

    # Right Conversation Pane
    $chatPane = New-Object System.Windows.Controls.Grid
    $chatPane.Background = New-Brush $t.WaBg
    [System.Windows.Controls.Grid]::SetColumn($chatPane, 1)
    [void]$body.Children.Add($chatPane)

    $cr0 = New-Object System.Windows.Controls.RowDefinition; $cr0.Height = New-Object System.Windows.GridLength(58)
    $cr1 = New-Object System.Windows.Controls.RowDefinition; $cr1.Height = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
    $cr2 = New-Object System.Windows.Controls.RowDefinition; $cr2.Height = New-Object System.Windows.GridLength(60)
    [void]$chatPane.RowDefinitions.Add($cr0); [void]$chatPane.RowDefinitions.Add($cr1); [void]$chatPane.RowDefinitions.Add($cr2)

    # Chat Header
    $cHdr = New-Object System.Windows.Controls.Border; $cHdr.Background = New-Brush $t.WaHdr; $cHdr.Padding = New-Object System.Windows.Thickness(18, 0, 18, 0)
    [System.Windows.Controls.Grid]::SetRow($cHdr, 0); [void]$chatPane.Children.Add($cHdr)
    $chStack = New-Object System.Windows.Controls.StackPanel; $chStack.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $chStack.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $chAv = New-Object System.Windows.Controls.Border; $chAv.Width = 38; $chAv.Height = 38; $chAv.CornerRadius = New-Object System.Windows.CornerRadius(19); $chAv.Margin = New-Object System.Windows.Thickness(0, 0, 12, 0)
    $chAv.Background = if ($showTranslation) { New-Brush "#38BDF8" } else { New-Brush "#25D366" }
    $chAvT = New-Object System.Windows.Controls.TextBlock; $chAvT.Text = if ($showTranslation) { "AB" } else { "ET" }; $chAvT.Foreground = [System.Windows.Media.Brushes]::White; $chAvT.FontWeight = [System.Windows.FontWeights]::Bold; $chAvT.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $chAvT.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $chAv.Child = $chAvT
    $chMeta = New-Object System.Windows.Controls.StackPanel; $chMeta.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $chName = New-Object System.Windows.Controls.TextBlock; $chName.Text = if ($showTranslation) { "Alexander (Berlin)" } else { "Engineering Team" }; $chName.Foreground = New-Brush $t.TextPri; $chName.FontSize = 14.5; $chName.FontWeight = [System.Windows.FontWeights]::SemiBold
    $chSub = New-Object System.Windows.Controls.TextBlock; $chSub.Text = if ($showTranslation) { "online  •  Auto-Translate Hover Enabled" } else { "Alice, Marco, Sofia, You" }; $chSub.Foreground = New-Brush $t.TextSec; $chSub.FontSize = 12
    [void]$chMeta.Children.Add($chName); [void]$chMeta.Children.Add($chSub)
    [void]$chStack.Children.Add($chAv); [void]$chStack.Children.Add($chMeta)
    $cHdr.Child = $chStack

    # Messages area
    $msgs = New-Object System.Windows.Controls.StackPanel; $msgs.Margin = New-Object System.Windows.Thickness(28, 22, 28, 16)
    [System.Windows.Controls.Grid]::SetRow($msgs, 1); [void]$chatPane.Children.Add($msgs)

    function Add-Bubble([string]$sender, [string]$senderColor, [string]$text, [string]$time, [bool]$isOut, [bool]$withHoverBtn = $false, [string]$translatedLang = "", [string]$translatedText = "") {
        $wrap = New-Object System.Windows.Controls.StackPanel
        $wrap.HorizontalAlignment = if ($isOut) { [System.Windows.HorizontalAlignment]::Right } else { [System.Windows.HorizontalAlignment]::Left }
        $wrap.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14)

        $rowSp = New-Object System.Windows.Controls.StackPanel; $rowSp.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $b = New-Object System.Windows.Controls.Border
        $b.Background = if ($isOut) { New-Brush $t.WaOut } else { New-Brush $t.WaIn }
        $b.CornerRadius = New-Object System.Windows.CornerRadius(10)
        $b.Padding = New-Object System.Windows.Thickness(14, 10, 14, 9)
        $b.MaxWidth = 520

        $bs = New-Object System.Windows.Controls.StackPanel
        if (-not $isOut -and $sender) {
            $st = New-Object System.Windows.Controls.TextBlock; $st.Text = $sender; $st.Foreground = New-Brush $senderColor; $st.FontSize = 12; $st.FontWeight = [System.Windows.FontWeights]::SemiBold; $st.Margin = New-Object System.Windows.Thickness(0, 0, 0, 3)
            [void]$bs.Children.Add($st)
        }
        $bt = New-Object System.Windows.Controls.TextBlock; $bt.Text = $text; $bt.Foreground = New-Brush $t.TextPri; $bt.FontSize = 13.5; $bt.TextWrapping = [System.Windows.TextWrapping]::Wrap
        [void]$bs.Children.Add($bt)

        if ($translatedText) {
            $tb = New-Object System.Windows.Controls.Border
            $tb.Background = New-Brush "#143326"
            $tb.BorderBrush = New-Brush "#22C55E"
            $tb.BorderThickness = New-Object System.Windows.Thickness(3, 0, 0, 0)
            $tb.CornerRadius = New-Object System.Windows.CornerRadius(0, 6, 6, 0)
            $tb.Padding = New-Object System.Windows.Thickness(10, 6, 10, 6)
            $tb.Margin = New-Object System.Windows.Thickness(0, 8, 0, 2)
            $ts = New-Object System.Windows.Controls.StackPanel
            $th = New-Object System.Windows.Controls.TextBlock; $th.Text = "🌐 $translatedLang"; $th.Foreground = New-Brush "#4ADE80"; $th.FontSize = 11; $th.FontWeight = [System.Windows.FontWeights]::SemiBold
            $tbody = New-Object System.Windows.Controls.TextBlock; $tbody.Text = $translatedText; $tbody.Foreground = New-Brush "#E2E8F0"; $tbody.FontSize = 13; $tbody.TextWrapping = [System.Windows.TextWrapping]::Wrap; $tbody.Margin = New-Object System.Windows.Thickness(0, 2, 0, 0)
            [void]$ts.Children.Add($th); [void]$ts.Children.Add($tbody)
            $tb.Child = $ts
            [void]$bs.Children.Add($tb)
        }

        $tm = New-Object System.Windows.Controls.TextBlock; $tm.Text = if ($isOut) { "$time ✓✓" } else { $time }; $tm.Foreground = if ($isOut) { New-Brush "#93C5FD" } else { New-Brush $t.TextMuted }; $tm.FontSize = 10.5; $tm.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right; $tm.Margin = New-Object System.Windows.Thickness(0, 4, 0, 0)
        [void]$bs.Children.Add($tm)
        $b.Child = $bs
        [void]$rowSp.Children.Add($b)

        if ($withHoverBtn) {
            $hb = New-Object System.Windows.Controls.Border
            $hb.Width = 34; $hb.Height = 34; $hb.CornerRadius = New-Object System.Windows.CornerRadius(17)
            $hb.Background = New-Brush "#1E3A5F"; $hb.BorderBrush = New-Brush "#3B82F6"; $hb.BorderThickness = New-Object System.Windows.Thickness(1.5)
            $hb.Margin = New-Object System.Windows.Thickness(10, 6, 0, 0); $hb.VerticalAlignment = [System.Windows.VerticalAlignment]::Top
            $hb.Child = New-SvgIcon $svgGlobe "#60A5FA" 18
            [void]$rowSp.Children.Add($hb)
        }

        [void]$wrap.Children.Add($rowSp)
        [void]$msgs.Children.Add($wrap)
    }

    if (-not $showTranslation) {
        Add-Bubble "Alice" "#38BDF8" "Morning team! Is the new HidaChat v1.6 release ready for Winget and GitHub?" "11:18" $false
        Add-Bubble "Marco" "#F59E0B" "All 2,239 regression tests passed. Portable roaming, Discord support, and OpenClaw / Hermes Tailscale tunneling are rock solid." "11:20" $false
        Add-Bubble "" "" "Awesome! Let's publish the updated screenshots and Winget installation guide today." "11:22" $true
        Add-Bubble "Sofia" "#EC4899" "Also confirmed instant tab preloading across all 5 platforms with zero reload lag." "11:24" $false
    } else {
        Add-Bubble "Alexander (Berlin)" "#38BDF8" "Guten Morgen! Hast du die neue Version von HidaChat mit Discord und OpenClaw schon ausprobiert?" "11:12" $false $true "Translated (DE → EN)" "Good morning! Have you already tried the new version of HidaChat with Discord and OpenClaw?"
        Add-Bubble "" "" "Yes! I'm running WhatsApp, Telegram, Discord, OpenClaw, and Hermes side by side in a single portable folder." "11:15" $true
        Add-Bubble "Alexander (Berlin)" "#38BDF8" "Perfekt! Kann man es jetzt auch direkt über winget auf Windows 11 installieren?" "11:18" $false $true "Translated (DE → EN)" "Perfect! Can you now also install it directly via winget on Windows 11?"
        Add-Bubble "" "" "Yes — just run: winget install hidaba.HidaChat" "11:19" $true
    }

    # Composer Bar
    $cFoot = New-Object System.Windows.Controls.Border; $cFoot.Background = New-Brush $t.WaHdr; $cFoot.Padding = New-Object System.Windows.Thickness(18, 10, 18, 10)
    [System.Windows.Controls.Grid]::SetRow($cFoot, 2); [void]$chatPane.Children.Add($cFoot)
    $inp = New-Object System.Windows.Controls.Border; $inp.Background = New-Brush $t.WaInput; $inp.CornerRadius = New-Object System.Windows.CornerRadius(8); $inp.Padding = New-Object System.Windows.Thickness(14, 9, 14, 9)
    $inpTxt = New-Object System.Windows.Controls.TextBlock; $inpTxt.Text = "Type a message..."; $inpTxt.Foreground = New-Brush $t.TextMuted; $inpTxt.FontSize = 13.5
    $inp.Child = $inpTxt
    $cFoot.Child = $inp

    return $body
}

# 1. screenshot_main.png (1280x760)
$mainCanvas = New-Object System.Windows.Controls.Grid
$mainCanvas.Background = New-Brush "#070B14"
$mainShell = Build-MainWindowShell $true "WhatsApp Work" (Build-WhatsAppChatBody $true $false) $true
$mainShell.Margin = New-Object System.Windows.Thickness(18)
[void]$mainCanvas.Children.Add($mainShell)
Save-VisualToPng $mainCanvas 1280 760 (Join-Path (Get-Location) "images\screenshot_main.png")

# 2. screenshot_translation.png (1280x760)
$transCanvas = New-Object System.Windows.Controls.Grid
$transCanvas.Background = New-Brush "#070B14"
$transShell = Build-MainWindowShell $true "WhatsApp Work" (Build-WhatsAppChatBody $true $true) $true
$transShell.Margin = New-Object System.Windows.Thickness(18)
[void]$transCanvas.Children.Add($transShell)
Save-VisualToPng $transCanvas 1280 760 (Join-Path (Get-Location) "images\screenshot_translation.png")

# 3. screenshot_toast.png (1280x720) — Windows 11 backdrop + real HidaChat MessagePopup + Windows Toast
$toastCanvas = New-Object System.Windows.Controls.Grid
$w11Bg = New-Object System.Windows.Media.LinearGradientBrush
$w11Bg.StartPoint = New-Object System.Windows.Point(0, 0); $w11Bg.EndPoint = New-Object System.Windows.Point(1, 1)
$w11Bg.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#0F172A"), 0.0)))
$w11Bg.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#1E3A5F"), 0.55)))
$w11Bg.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#0B1120"), 1.0)))
$toastCanvas.Background = $w11Bg

# Subtle dimmed HidaChat window in background
$bgShell = Build-MainWindowShell $true "WhatsApp Work" (Build-WhatsAppChatBody $true $false) $false
$bgShell.Width = 960; $bgShell.Height = 560; $bgShell.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Left; $bgShell.VerticalAlignment = [System.Windows.VerticalAlignment]::Top
$bgShell.Margin = New-Object System.Windows.Thickness(40, 36, 0, 0); $bgShell.Opacity = 0.55
[void]$toastCanvas.Children.Add($bgShell)

# Right-bottom notification stack
$notifStack = New-Object System.Windows.Controls.StackPanel
$notifStack.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
$notifStack.VerticalAlignment = [System.Windows.VerticalAlignment]::Bottom
$notifStack.Margin = New-Object System.Windows.Thickness(0, 0, 28, 72)

function New-MessagePopupCard([string]$accentHex, [string]$svgIcon, [string]$sender, [string]$account, [string]$msg) {
    $card = New-Object System.Windows.Controls.Border
    $card.Width = 376; $card.Background = New-Brush "#1E293B"; $card.BorderBrush = New-Brush "#475569"; $card.BorderThickness = New-Object System.Windows.Thickness(1)
    $card.CornerRadius = New-Object System.Windows.CornerRadius(8); $card.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14); $card.ClipToBounds = $true
    $sh = New-Object System.Windows.Media.Effects.DropShadowEffect; $sh.BlurRadius = 24; $sh.ShadowDepth = 6; $sh.Opacity = 0.55
    $card.Effect = $sh

    $cg = New-Object System.Windows.Controls.Grid
    $cc0 = New-Object System.Windows.Controls.ColumnDefinition; $cc0.Width = New-Object System.Windows.GridLength(4)
    $cc1 = New-Object System.Windows.Controls.ColumnDefinition; $cc1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
    [void]$cg.ColumnDefinitions.Add($cc0); [void]$cg.ColumnDefinitions.Add($cc1)

    $bar = New-Object System.Windows.Controls.Border; $bar.Background = New-Brush $accentHex
    [System.Windows.Controls.Grid]::SetColumn($bar, 0); [void]$cg.Children.Add($bar)

    $body = New-Object System.Windows.Controls.StackPanel; $body.Margin = New-Object System.Windows.Thickness(14, 12, 14, 12)
    [System.Windows.Controls.Grid]::SetColumn($body, 1)

    $hdr = New-Object System.Windows.Controls.Grid
    $hLeft = New-Object System.Windows.Controls.StackPanel; $hLeft.Orientation = [System.Windows.Controls.Orientation]::Horizontal
    $pb = New-Object System.Windows.Controls.Border; $pb.Width = 22; $pb.Height = 22; $pb.CornerRadius = New-Object System.Windows.CornerRadius(6); $pb.Background = New-Brush $accentHex
    $pb.Child = New-SvgIcon $svgIcon "#FFFFFF" 12
    $sn = New-Object System.Windows.Controls.TextBlock; $sn.Text = $sender; $sn.Foreground = New-Brush "#F1F5F9"; $sn.FontSize = 13.5; $sn.FontWeight = [System.Windows.FontWeights]::SemiBold; $sn.Margin = New-Object System.Windows.Thickness(8, 0, 0, 0); $sn.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    [void]$hLeft.Children.Add($pb); [void]$hLeft.Children.Add($sn)
    $closeX = New-Object System.Windows.Controls.TextBlock; $closeX.Text = "✕"; $closeX.Foreground = New-Brush "#64748B"; $closeX.FontSize = 11; $closeX.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right; $closeX.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    [void]$hdr.Children.Add($hLeft); [void]$hdr.Children.Add($closeX)
    [void]$body.Children.Add($hdr)

    $accTxt = New-Object System.Windows.Controls.TextBlock; $accTxt.Text = $account; $accTxt.Foreground = New-Brush "#94A3B8"; $accTxt.FontSize = 11; $accTxt.Margin = New-Object System.Windows.Thickness(30, 1, 0, 5)
    [void]$body.Children.Add($accTxt)

    $mTxt = New-Object System.Windows.Controls.TextBlock; $mTxt.Text = $msg; $mTxt.Foreground = New-Brush "#E2E8F0"; $mTxt.FontSize = 12.5; $mTxt.TextWrapping = [System.Windows.TextWrapping]::Wrap; $mTxt.Margin = New-Object System.Windows.Thickness(30, 0, 0, 0)
    [void]$body.Children.Add($mTxt)

    [void]$cg.Children.Add($body)
    $card.Child = $cg
    return $card
}

[void]$notifStack.Children.Add((New-MessagePopupCard "#25D366" $svgWhatsApp "Sarah Jenkins" "WhatsApp Work  •  HidaChat Overlay Popup" "Hey! Can you send the Q4 release summary before 3 PM?"))
[void]$notifStack.Children.Add((New-MessagePopupCard "#24A1DE" $svgTelegram "DevOps Channel" "Telegram  •  HidaChat Overlay Popup" "Build #412 succeeded — HidaChat v1.6.18-beta ready."))
[void]$notifStack.Children.Add((New-MessagePopupCard "#5865F2" $svgDiscord  "#announcements" "Discord  •  Native Windows 11 Toast" "@team New Winget manifest is now live: winget install hidaba.HidaChat"))
[void]$toastCanvas.Children.Add($notifStack)

# Windows 11 Taskbar at bottom
$taskbar = New-Object System.Windows.Controls.Border
$taskbar.Height = 48; $taskbar.Background = New-Brush "#D9111827"; $taskbar.BorderBrush = New-Brush "#334155"; $taskbar.BorderThickness = New-Object System.Windows.Thickness(0, 1, 0, 0)
$taskbar.VerticalAlignment = [System.Windows.VerticalAlignment]::Bottom
$tbInner = New-Object System.Windows.Controls.Grid; $tbInner.Margin = New-Object System.Windows.Thickness(20, 0, 20, 0)
$tbCenter = New-Object System.Windows.Controls.StackPanel; $tbCenter.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $tbCenter.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $tbCenter.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
$tbAppBtn = New-Object System.Windows.Controls.Border; $tbAppBtn.Background = New-Brush "#273549"; $tbAppBtn.CornerRadius = New-Object System.Windows.CornerRadius(6); $tbAppBtn.Padding = New-Object System.Windows.Thickness(10, 6, 10, 6)
$tbAppSp = New-Object System.Windows.Controls.StackPanel; $tbAppSp.Orientation = [System.Windows.Controls.Orientation]::Horizontal
$tbIco = New-Object System.Windows.Controls.Image; $tbIco.Source = New-Object System.Windows.Media.Imaging.BitmapImage(New-Object System.Uri($IconPath)); $tbIco.Width = 20; $tbIco.Height = 20
$tbLbl = New-Object System.Windows.Controls.TextBlock; $tbLbl.Text = "HidaChat"; $tbLbl.Foreground = New-Brush "#F1F5F9"; $tbLbl.FontSize = 12; $tbLbl.FontWeight = [System.Windows.FontWeights]::SemiBold; $tbLbl.Margin = New-Object System.Windows.Thickness(8, 0, 0, 0); $tbLbl.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
[void]$tbAppSp.Children.Add($tbIco); [void]$tbAppSp.Children.Add($tbLbl)
$tbAppBtn.Child = $tbAppSp
[void]$tbCenter.Children.Add($tbAppBtn)
[void]$tbInner.Children.Add($tbCenter)

$trayRight = New-Object System.Windows.Controls.StackPanel; $trayRight.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $trayRight.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right; $trayRight.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
$trayBadge = New-Object System.Windows.Controls.Border; $trayBadge.Background = New-Brush "#22C55E"; $trayBadge.CornerRadius = New-Object System.Windows.CornerRadius(8); $trayBadge.Padding = New-Object System.Windows.Thickness(7, 2, 7, 2); $trayBadge.Margin = New-Object System.Windows.Thickness(0, 0, 14, 0)
$tbt = New-Object System.Windows.Controls.TextBlock; $tbt.Text = "5 unread"; $tbt.Foreground = New-Brush "#0B141A"; $tbt.FontSize = 11; $tbt.FontWeight = [System.Windows.FontWeights]::Bold
$trayBadge.Child = $tbt
$clock = New-Object System.Windows.Controls.TextBlock; $clock.Text = "11:25`n27/12/2026"; $clock.Foreground = New-Brush "#E2E8F0"; $clock.FontSize = 11; $clock.TextAlignment = [System.Windows.TextAlignment]::Right
[void]$trayRight.Children.Add($trayBadge); [void]$trayRight.Children.Add($clock)
[void]$tbInner.Children.Add($trayRight)
$taskbar.Child = $tbInner
[void]$toastCanvas.Children.Add($taskbar)

Save-VisualToPng $toastCanvas 1280 720 (Join-Path (Get-Location) "images\screenshot_toast.png")

# 4. screenshot_themes.png (1400x760) — Side-by-side HidaChat Fluent Dark vs Fluent Light (Settings + MainWindow feel)
function Build-SettingsMock([bool]$isDark) {
    $t = Get-Theme $isDark
    $card = New-Object System.Windows.Controls.Border
    $card.Background = New-Brush $t.AppBg; $card.BorderBrush = New-Brush $t.BorderStrong; $card.BorderThickness = New-Object System.Windows.Thickness(1); $card.CornerRadius = New-Object System.Windows.CornerRadius(10); $card.ClipToBounds = $true

    $g = New-Object System.Windows.Controls.Grid
    $r0 = New-Object System.Windows.Controls.RowDefinition; $r0.Height = New-Object System.Windows.GridLength(40)
    $r1 = New-Object System.Windows.Controls.RowDefinition; $r1.Height = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
    [void]$g.RowDefinitions.Add($r0); [void]$g.RowDefinitions.Add($r1)

    $hdr = New-Object System.Windows.Controls.Border; $hdr.Background = New-Brush $t.Surface; $hdr.BorderBrush = New-Brush $t.Border; $hdr.BorderThickness = New-Object System.Windows.Thickness(0, 0, 0, 1); $hdr.Padding = New-Object System.Windows.Thickness(14, 0, 14, 0)
    [System.Windows.Controls.Grid]::SetRow($hdr, 0); [void]$g.Children.Add($hdr)
    $ht = New-Object System.Windows.Controls.TextBlock; $ht.Text = "HidaChat — Settings ($AppVersion)"; $ht.Foreground = New-Brush $t.TextPri; $ht.FontSize = 13.5; $ht.FontWeight = [System.Windows.FontWeights]::SemiBold; $ht.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $hdr.Child = $ht

    $body = New-Object System.Windows.Controls.Grid
    [System.Windows.Controls.Grid]::SetRow($body, 1); [void]$g.Children.Add($body)
    $bc0 = New-Object System.Windows.Controls.ColumnDefinition; $bc0.Width = New-Object System.Windows.GridLength(175)
    $bc1 = New-Object System.Windows.Controls.ColumnDefinition; $bc1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
    [void]$body.ColumnDefinitions.Add($bc0); [void]$body.ColumnDefinitions.Add($bc1)

    # Fluent Sidebar
    $nav = New-Object System.Windows.Controls.Border; $nav.Background = New-Brush $t.Surface; $nav.BorderBrush = New-Brush $t.Border; $nav.BorderThickness = New-Object System.Windows.Thickness(0, 0, 1, 0); $nav.Padding = New-Object System.Windows.Thickness(10, 14, 10, 14)
    [System.Windows.Controls.Grid]::SetColumn($nav, 0); [void]$body.Children.Add($nav)
    $ns = New-Object System.Windows.Controls.StackPanel
    foreach ($item in @(@("General",$false), @("Accounts (5)",$false), @("Appearance",$true), @("Notifications",$false), @("Translation",$false), @("Network Drives",$false), @("Updates",$false))) {
        $ni = New-Object System.Windows.Controls.Border; $ni.CornerRadius = New-Object System.Windows.CornerRadius(6); $ni.Padding = New-Object System.Windows.Thickness(12, 8, 12, 8); $ni.Margin = New-Object System.Windows.Thickness(0, 0, 0, 4)
        $ni.Background = if ($item[1]) { New-Brush $t.AccentSubtle } else { [System.Windows.Media.Brushes]::Transparent }
        $nt = New-Object System.Windows.Controls.TextBlock; $nt.Text = $item[0]; $nt.FontSize = 13; $nt.FontWeight = if ($item[1]) { [System.Windows.FontWeights]::SemiBold } else { [System.Windows.FontWeights]::Normal }
        $nt.Foreground = if ($item[1]) { New-Brush $t.Accent } else { New-Brush $t.TextSec }
        $ni.Child = $nt; [void]$ns.Children.Add($ni)
    }
    $nav.Child = $ns

    # Right Settings Cards
    $content = New-Object System.Windows.Controls.StackPanel; $content.Margin = New-Object System.Windows.Thickness(20, 18, 20, 18)
    [System.Windows.Controls.Grid]::SetColumn($content, 1); [void]$body.Children.Add($content)

    $secTitle = New-Object System.Windows.Controls.TextBlock; $secTitle.Text = "Appearance & Theme"; $secTitle.Foreground = New-Brush $t.TextPri; $secTitle.FontSize = 18; $secTitle.FontWeight = [System.Windows.FontWeights]::Bold; $secTitle.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14)
    [void]$content.Children.Add($secTitle)

    # Theme Card
    $c1 = New-Object System.Windows.Controls.Border; $c1.Background = New-Brush $t.Surface; $c1.BorderBrush = New-Brush $t.Border; $c1.BorderThickness = New-Object System.Windows.Thickness(1); $c1.CornerRadius = New-Object System.Windows.CornerRadius(10); $c1.Padding = New-Object System.Windows.Thickness(16); $c1.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14)
    $c1s = New-Object System.Windows.Controls.StackPanel
    $c1h = New-Object System.Windows.Controls.TextBlock; $c1h.Text = "Application Theme"; $c1h.Foreground = New-Brush $t.TextPri; $c1h.FontSize = 14; $c1h.FontWeight = [System.Windows.FontWeights]::SemiBold; $c1h.Margin = New-Object System.Windows.Thickness(0, 0, 0, 8)
    $c1d = New-Object System.Windows.Controls.Border; $c1d.Background = New-Brush $t.SurfaceElev; $c1d.BorderBrush = New-Brush $t.BorderStrong; $c1d.BorderThickness = New-Object System.Windows.Thickness(1); $c1d.CornerRadius = New-Object System.Windows.CornerRadius(6); $c1d.Padding = New-Object System.Windows.Thickness(12, 8, 12, 8)
    $c1dt = New-Object System.Windows.Controls.TextBlock; $c1dt.Text = if ($isDark) { "Fluent Dark (Active)  ▾" } else { "Fluent Light (Active)  ▾" }; $c1dt.Foreground = New-Brush $t.TextPri; $c1dt.FontSize = 13
    $c1d.Child = $c1dt
    $c1hint = New-Object System.Windows.Controls.TextBlock; $c1hint.Text = "Automatically syncs with Windows 11 system theme and injects dark/light styling into WhatsApp & Telegram."; $c1hint.Foreground = New-Brush $t.TextSec; $c1hint.FontSize = 11.5; $c1hint.TextWrapping = [System.Windows.TextWrapping]::Wrap; $c1hint.Margin = New-Object System.Windows.Thickness(0, 8, 0, 0)
    [void]$c1s.Children.Add($c1h); [void]$c1s.Children.Add($c1d); [void]$c1s.Children.Add($c1hint)
    $c1.Child = $c1s
    [void]$content.Children.Add($c1)

    # Accent Color Card
    $c2 = New-Object System.Windows.Controls.Border; $c2.Background = New-Brush $t.Surface; $c2.BorderBrush = New-Brush $t.Border; $c2.BorderThickness = New-Object System.Windows.Thickness(1); $c2.CornerRadius = New-Object System.Windows.CornerRadius(10); $c2.Padding = New-Object System.Windows.Thickness(16); $c2.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14)
    $c2s = New-Object System.Windows.Controls.StackPanel
    $c2h = New-Object System.Windows.Controls.TextBlock; $c2h.Text = "Accent Palette & Platform Badges"; $c2h.Foreground = New-Brush $t.TextPri; $c2h.FontSize = 14; $c2h.FontWeight = [System.Windows.FontWeights]::SemiBold; $c2h.Margin = New-Object System.Windows.Thickness(0, 0, 0, 10)
    $swatches = New-Object System.Windows.Controls.StackPanel; $swatches.Orientation = [System.Windows.Controls.Orientation]::Horizontal
    foreach ($hex in @("#3B82F6", "#25D366", "#24A1DE", "#5865F2", "#FF5722", "#00B0FF")) {
        $el = New-Object System.Windows.Shapes.Ellipse; $el.Width = 22; $el.Height = 22; $el.Fill = New-Brush $hex; $el.Margin = New-Object System.Windows.Thickness(0, 0, 10, 0)
        [void]$swatches.Children.Add($el)
    }
    [void]$c2s.Children.Add($c2h); [void]$c2s.Children.Add($swatches)
    $c2.Child = $c2s
    [void]$content.Children.Add($c2)

    # Language & Portability Card
    $c3 = New-Object System.Windows.Controls.Border; $c3.Background = New-Brush $t.Surface; $c3.BorderBrush = New-Brush $t.Border; $c3.BorderThickness = New-Object System.Windows.Thickness(1); $c3.CornerRadius = New-Object System.Windows.CornerRadius(10); $c3.Padding = New-Object System.Windows.Thickness(16)
    $c3s = New-Object System.Windows.Controls.StackPanel
    $c3h = New-Object System.Windows.Controls.TextBlock; $c3h.Text = "Interface Language & 100% Portable Storage"; $c3h.Foreground = New-Brush $t.TextPri; $c3h.FontSize = 14; $c3h.FontWeight = [System.Windows.FontWeights]::SemiBold; $c3h.Margin = New-Object System.Windows.Thickness(0, 0, 0, 6)
    $c3t = New-Object System.Windows.Controls.TextBlock; $c3t.Text = "EN • IT • FR • ES • DE   |   Profiles: .\data\webview\"; $c3t.Foreground = New-Brush $t.TextSec; $c3t.FontSize = 12.5
    [void]$c3s.Children.Add($c3h); [void]$c3s.Children.Add($c3t)
    $c3.Child = $c3s
    [void]$content.Children.Add($c3)

    $card.Child = $g
    return $card
}

$themesCanvas = New-Object System.Windows.Controls.Grid
$themesCanvas.Background = New-Brush "#0B1120"
$tc0 = New-Object System.Windows.Controls.ColumnDefinition; $tc0.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
$tc1 = New-Object System.Windows.Controls.ColumnDefinition; $tc1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
[void]$themesCanvas.ColumnDefinitions.Add($tc0); [void]$themesCanvas.ColumnDefinitions.Add($tc1)

$tr0 = New-Object System.Windows.Controls.RowDefinition; $tr0.Height = New-Object System.Windows.GridLength(58)
$tr1 = New-Object System.Windows.Controls.RowDefinition; $tr1.Height = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
[void]$themesCanvas.RowDefinitions.Add($tr0); [void]$themesCanvas.RowDefinitions.Add($tr1)

$darkLbl = New-Object System.Windows.Controls.TextBlock; $darkLbl.Text = "FLUENT DARK THEME"; $darkLbl.Foreground = New-Brush "#F1F5F9"; $darkLbl.FontSize = 18; $darkLbl.FontWeight = [System.Windows.FontWeights]::Bold; $darkLbl.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $darkLbl.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
[System.Windows.Controls.Grid]::SetRow($darkLbl, 0); [System.Windows.Controls.Grid]::SetColumn($darkLbl, 0); [void]$themesCanvas.Children.Add($darkLbl)

$lightLbl = New-Object System.Windows.Controls.TextBlock; $lightLbl.Text = "FLUENT LIGHT THEME"; $lightLbl.Foreground = New-Brush "#F1F5F9"; $lightLbl.FontSize = 18; $lightLbl.FontWeight = [System.Windows.FontWeights]::Bold; $lightLbl.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $lightLbl.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
[System.Windows.Controls.Grid]::SetRow($lightLbl, 0); [System.Windows.Controls.Grid]::SetColumn($lightLbl, 1); [void]$themesCanvas.Children.Add($lightLbl)

$darkPane = Build-SettingsMock $true; $darkPane.Margin = New-Object System.Windows.Thickness(24, 4, 12, 24)
[System.Windows.Controls.Grid]::SetRow($darkPane, 1); [System.Windows.Controls.Grid]::SetColumn($darkPane, 0); [void]$themesCanvas.Children.Add($darkPane)

$lightPane = Build-SettingsMock $false; $lightPane.Margin = New-Object System.Windows.Thickness(12, 4, 24, 24)
[System.Windows.Controls.Grid]::SetRow($lightPane, 1); [System.Windows.Controls.Grid]::SetColumn($lightPane, 1); [void]$themesCanvas.Children.Add($lightPane)

Save-VisualToPng $themesCanvas 1400 660 (Join-Path (Get-Location) "images\screenshot_themes.png")

# 5. screenshot_bulksender.png (1280x760) — BulkSenderWindow Fluent Dark
$t = Get-Theme $true
$bulkCanvas = New-Object System.Windows.Controls.Grid; $bulkCanvas.Background = New-Brush "#070B14"
$bulkWin = New-Object System.Windows.Controls.Border
$bulkWin.Margin = New-Object System.Windows.Thickness(18); $bulkWin.Background = New-Brush $t.AppBg; $bulkWin.BorderBrush = New-Brush $t.BorderStrong; $bulkWin.BorderThickness = New-Object System.Windows.Thickness(1); $bulkWin.CornerRadius = New-Object System.Windows.CornerRadius(10); $bulkWin.ClipToBounds = $true

$bgGrid = New-Object System.Windows.Controls.Grid
$br0 = New-Object System.Windows.Controls.RowDefinition; $br0.Height = New-Object System.Windows.GridLength(62)
$br1 = New-Object System.Windows.Controls.RowDefinition; $br1.Height = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
$br2 = New-Object System.Windows.Controls.RowDefinition; $br2.Height = New-Object System.Windows.GridLength(62)
[void]$bgGrid.RowDefinitions.Add($br0); [void]$bgGrid.RowDefinitions.Add($br1); [void]$bgGrid.RowDefinitions.Add($br2)

# Top context bar
$bHdr = New-Object System.Windows.Controls.Border; $bHdr.Background = New-Brush $t.Surface; $bHdr.BorderBrush = New-Brush $t.Border; $bHdr.BorderThickness = New-Object System.Windows.Thickness(0, 0, 0, 1); $bHdr.Padding = New-Object System.Windows.Thickness(20, 0, 20, 0)
[System.Windows.Controls.Grid]::SetRow($bHdr, 0); [void]$bgGrid.Children.Add($bHdr)
$bhg = New-Object System.Windows.Controls.Grid
$bhLeft = New-Object System.Windows.Controls.StackPanel; $bhLeft.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $bhLeft.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
$bIconBox = New-Object System.Windows.Controls.Border; $bIconBox.Width = 34; $bIconBox.Height = 34; $bIconBox.CornerRadius = New-Object System.Windows.CornerRadius(8); $bIconBox.Background = New-Brush $t.AppBg; $bIconBox.BorderBrush = New-Brush $t.Border; $bIconBox.BorderThickness = New-Object System.Windows.Thickness(1); $bIconBox.Margin = New-Object System.Windows.Thickness(0, 0, 12, 0)
$bIconBox.Child = New-SvgIcon $svgBulk $t.Accent 18
$bhTitles = New-Object System.Windows.Controls.StackPanel
$bhT1 = New-Object System.Windows.Controls.TextBlock; $bhT1.Text = "Bulk Sender (Excel / CSV) — HidaChat"; $bhT1.Foreground = New-Brush $t.TextPri; $bhT1.FontSize = 15; $bhT1.FontWeight = [System.Windows.FontWeights]::Bold
$bhT2 = New-Object System.Windows.Controls.TextBlock; $bhT2.Text = "Active Account: WhatsApp Work  •  Anti-Spam Jitter Delay: 30–45s"; $bhT2.Foreground = New-Brush $t.TextSec; $bhT2.FontSize = 12
[void]$bhTitles.Children.Add($bhT1); [void]$bhTitles.Children.Add($bhT2)
[void]$bhLeft.Children.Add($bIconBox); [void]$bhLeft.Children.Add($bhTitles)
[void]$bhg.Children.Add($bhLeft)

$importBtn = New-Object System.Windows.Controls.Border; $importBtn.Background = New-Brush $t.Accent; $importBtn.CornerRadius = New-Object System.Windows.CornerRadius(6); $importBtn.Padding = New-Object System.Windows.Thickness(14, 7, 14, 7); $importBtn.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right; $importBtn.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
$ibt = New-Object System.Windows.Controls.TextBlock; $ibt.Text = "Import Excel / CSV"; $ibt.Foreground = [System.Windows.Media.Brushes]::White; $ibt.FontSize = 12.5; $ibt.FontWeight = [System.Windows.FontWeights]::SemiBold
$importBtn.Child = $ibt
[void]$bhg.Children.Add($importBtn)
$bHdr.Child = $bhg

# Center Split (Contacts Table + Template Composer)
$bBody = New-Object System.Windows.Controls.Grid; $bBody.Margin = New-Object System.Windows.Thickness(18)
[System.Windows.Controls.Grid]::SetRow($bBody, 1); [void]$bgGrid.Children.Add($bBody)
$bc0 = New-Object System.Windows.Controls.ColumnDefinition; $bc0.Width = New-Object System.Windows.GridLength(1.25, [System.Windows.GridUnitType]::Star)
$bc1 = New-Object System.Windows.Controls.ColumnDefinition; $bc1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
[void]$bBody.ColumnDefinitions.Add($bc0); [void]$bBody.ColumnDefinitions.Add($bc1)

# Contacts Table Card
$tblCard = New-Object System.Windows.Controls.Border; $tblCard.Background = New-Brush $t.Surface; $tblCard.BorderBrush = New-Brush $t.Border; $tblCard.BorderThickness = New-Object System.Windows.Thickness(1); $tblCard.CornerRadius = New-Object System.Windows.CornerRadius(10); $tblCard.Margin = New-Object System.Windows.Thickness(0, 0, 12, 0); $tblCard.Padding = New-Object System.Windows.Thickness(16)
[System.Windows.Controls.Grid]::SetColumn($tblCard, 0); [void]$bBody.Children.Add($tblCard)
$tblStack = New-Object System.Windows.Controls.StackPanel
$tblTitle = New-Object System.Windows.Controls.TextBlock; $tblTitle.Text = "Imported Contacts (contacts_q4.xlsx — 5 rows)"; $tblTitle.Foreground = New-Brush $t.TextPri; $tblTitle.FontSize = 14; $tblTitle.FontWeight = [System.Windows.FontWeights]::SemiBold; $tblTitle.Margin = New-Object System.Windows.Thickness(0, 0, 0, 12)
[void]$tblStack.Children.Add($tblTitle)

$rows = @(
    @("Name", "Company", "Phone / User", "Status", $t.TextMuted, $true),
    @("Marco Bianchi", "Acme Labs", "+39 340 ••• 4821", "Sent ✔", "#22C55E", $false),
    @("Elena Conti", "Nordic Studio", "+39 348 ••• 9012", "Sent ✔", "#22C55E", $false),
    @("Lukas Weber", "Berlin Tech", "+49 170 ••• 3340", "Sending...", "#38BDF8", $false),
    @("Claire Dupont", "Lumiere SAS", "+33 612 ••• 7781", "Pending", "#94A3B8", $false),
    @("Sofia Rossi", "Hida Systems", "+39 333 ••• 1190", "Pending", "#94A3B8", $false)
)
foreach ($r in $rows) {
    $rb = New-Object System.Windows.Controls.Border
    $rb.Background = if ($r[5]) { New-Brush $t.SurfaceElev } else { [System.Windows.Media.Brushes]::Transparent }
    $rb.BorderBrush = New-Brush $t.Border; $rb.BorderThickness = New-Object System.Windows.Thickness(0, 0, 0, 1); $rb.Padding = New-Object System.Windows.Thickness(10, 10, 10, 10)
    $rg = New-Object System.Windows.Controls.Grid
    for ($i = 0; $i -lt 4; $i++) { $cd = New-Object System.Windows.Controls.ColumnDefinition; $cd.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star); [void]$rg.ColumnDefinitions.Add($cd) }
    for ($i = 0; $i -lt 4; $i++) {
        $ct = New-Object System.Windows.Controls.TextBlock; $ct.Text = $r[$i]; $ct.FontSize = 12.5
        $ct.FontWeight = if ($r[5] -or $i -eq 3) { [System.Windows.FontWeights]::SemiBold } else { [System.Windows.FontWeights]::Normal }
        $ct.Foreground = if ($i -eq 3) { New-Brush $r[4] } elseif ($r[5]) { New-Brush $t.TextSec } else { New-Brush $t.TextPri }
        [System.Windows.Controls.Grid]::SetColumn($ct, $i); [void]$rg.Children.Add($ct)
    }
    $rb.Child = $rg
    [void]$tblStack.Children.Add($rb)
}
$tblCard.Child = $tblStack

# Right Template & Live Preview Card
$tplCard = New-Object System.Windows.Controls.Border; $tplCard.Background = New-Brush $t.Surface; $tplCard.BorderBrush = New-Brush $t.Border; $tplCard.BorderThickness = New-Object System.Windows.Thickness(1); $tplCard.CornerRadius = New-Object System.Windows.CornerRadius(10); $tplCard.Padding = New-Object System.Windows.Thickness(16)
[System.Windows.Controls.Grid]::SetColumn($tplCard, 1); [void]$bBody.Children.Add($tplCard)
$tplStack = New-Object System.Windows.Controls.StackPanel
$tplTitle = New-Object System.Windows.Controls.TextBlock; $tplTitle.Text = "Message Template & Dynamic Placeholders"; $tplTitle.Foreground = New-Brush $t.TextPri; $tplTitle.FontSize = 14; $tplTitle.FontWeight = [System.Windows.FontWeights]::SemiBold; $tplTitle.Margin = New-Object System.Windows.Thickness(0, 0, 0, 10)
[void]$tplStack.Children.Add($tplTitle)

$chips = New-Object System.Windows.Controls.WrapPanel; $chips.Margin = New-Object System.Windows.Thickness(0, 0, 0, 10)
foreach ($tag in @("{Nome}", "{Cognome}", "{Azienda}", "{Telefono}", "{Username}", "{Testo}")) {
    $ch = New-Object System.Windows.Controls.Border; $ch.Background = New-Brush $t.AccentSubtle; $ch.BorderBrush = New-Brush $t.Border; $ch.BorderThickness = New-Object System.Windows.Thickness(1); $ch.CornerRadius = New-Object System.Windows.CornerRadius(6); $ch.Padding = New-Object System.Windows.Thickness(9, 4, 9, 4); $ch.Margin = New-Object System.Windows.Thickness(0, 0, 6, 6)
    $cht = New-Object System.Windows.Controls.TextBlock; $cht.Text = $tag; $cht.Foreground = New-Brush "#60A5FA"; $cht.FontSize = 11.5; $cht.FontWeight = [System.Windows.FontWeights]::SemiBold
    $ch.Child = $cht; [void]$chips.Children.Add($ch)
}
[void]$tplStack.Children.Add($chips)

$editor = New-Object System.Windows.Controls.Border; $editor.Background = New-Brush $t.AppBg; $editor.BorderBrush = New-Brush $t.BorderStrong; $editor.BorderThickness = New-Object System.Windows.Thickness(1); $editor.CornerRadius = New-Object System.Windows.CornerRadius(8); $editor.Padding = New-Object System.Windows.Thickness(12); $editor.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14)
$edTxt = New-Object System.Windows.Controls.TextBlock; $edTxt.Text = "Hi {Nome},`n`nHidaChat v1.6 is now available for {Azienda} via Winget and portable ZIP!`n`nBest regards, Massimo"; $edTxt.Foreground = New-Brush $t.TextPri; $edTxt.FontSize = 12.5; $edTxt.TextWrapping = [System.Windows.TextWrapping]::Wrap
$editor.Child = $edTxt; [void]$tplStack.Children.Add($editor)

$prevLbl = New-Object System.Windows.Controls.TextBlock; $prevLbl.Text = "Live Preview (Lukas Weber — Berlin Tech)"; $prevLbl.Foreground = New-Brush $t.TextSec; $prevLbl.FontSize = 12; $prevLbl.FontWeight = [System.Windows.FontWeights]::SemiBold; $prevLbl.Margin = New-Object System.Windows.Thickness(0, 0, 0, 6)
[void]$tplStack.Children.Add($prevLbl)

$prevBox = New-Object System.Windows.Controls.Border; $prevBox.Background = New-Brush "#005C4B"; $prevBox.CornerRadius = New-Object System.Windows.CornerRadius(10); $prevBox.Padding = New-Object System.Windows.Thickness(12)
$prevTxt = New-Object System.Windows.Controls.TextBlock; $prevTxt.Text = "Hi Lukas,`n`nHidaChat v1.6 is now available for Berlin Tech via Winget and portable ZIP!`n`nBest regards, Massimo"; $prevTxt.Foreground = New-Brush "#F1F5F9"; $prevTxt.FontSize = 12.5; $prevTxt.TextWrapping = [System.Windows.TextWrapping]::Wrap
$prevBox.Child = $prevTxt; [void]$tplStack.Children.Add($prevBox)
$tplCard.Child = $tplStack

# Bottom Execution Bar
$bFoot = New-Object System.Windows.Controls.Border; $bFoot.Background = New-Brush $t.Surface; $bFoot.BorderBrush = New-Brush $t.Border; $bFoot.BorderThickness = New-Object System.Windows.Thickness(0, 1, 0, 0); $bFoot.Padding = New-Object System.Windows.Thickness(20, 0, 20, 0)
[System.Windows.Controls.Grid]::SetRow($bFoot, 2); [void]$bgGrid.Children.Add($bFoot)
$bfg = New-Object System.Windows.Controls.Grid
$bfStat = New-Object System.Windows.Controls.TextBlock; $bfStat.Text = "Progress: 2 / 5 sent  •  Next message in 34s (Anti-Spam Guard Active)"; $bfStat.Foreground = New-Brush "#4ADE80"; $bfStat.FontSize = 12.5; $bfStat.FontWeight = [System.Windows.FontWeights]::SemiBold; $bfStat.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
[void]$bfg.Children.Add($bfStat)

$bfBtns = New-Object System.Windows.Controls.StackPanel; $bfBtns.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $bfBtns.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right; $bfBtns.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
foreach ($act in @(@("Pause", "#334155", "#F1F5F9"), @("Stop", "#EF4444", "#FFFFFF"))) {
    $ab = New-Object System.Windows.Controls.Border; $ab.Background = New-Brush $act[1]; $ab.CornerRadius = New-Object System.Windows.CornerRadius(6); $ab.Padding = New-Object System.Windows.Thickness(16, 7, 16, 7); $ab.Margin = New-Object System.Windows.Thickness(8, 0, 0, 0)
    $at = New-Object System.Windows.Controls.TextBlock; $at.Text = $act[0]; $at.Foreground = New-Brush $act[2]; $at.FontSize = 12.5; $at.FontWeight = [System.Windows.FontWeights]::SemiBold
    $ab.Child = $at; [void]$bfBtns.Children.Add($ab)
}
[void]$bfg.Children.Add($bfBtns)
$bFoot.Child = $bfg

$bulkWin.Child = $bgGrid
[void]$bulkCanvas.Children.Add($bulkWin)
Save-VisualToPng $bulkCanvas 1280 760 (Join-Path (Get-Location) "images\screenshot_bulksender.png")

Write-Host "All screenshots generated successfully!"
