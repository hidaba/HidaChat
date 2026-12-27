# Generates the GitHub social preview banner (1280x640) using WPF vector rendering.
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

$ErrorActionPreference = "Stop"

function New-Brush([string]$hex) {
    return New-Object System.Windows.Media.SolidColorBrush([System.Windows.Media.ColorConverter]::ConvertFromString($hex))
}

function New-SvgIcon([string]$pathData, [string]$hexColor, [double]$size = 14) {
    $path = New-Object System.Windows.Shapes.Path
    $path.Data = [System.Windows.Media.Geometry]::Parse($pathData)
    $path.Fill = New-Brush $hexColor
    $path.Width = $size
    $path.Height = $size
    $path.Stretch = [System.Windows.Media.Stretch]::Uniform
    $path.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    return $path
}

$svgWhatsApp = "M12.04 2C6.58 2 2.13 6.45 2.13 11.91C2.13 13.66 2.59 15.36 3.45 16.86L2.05 22L7.3 20.62C8.75 21.41 10.38 21.83 12.04 21.83C17.5 21.83 21.95 17.38 21.95 11.92C21.95 9.27 20.92 6.78 19.05 4.91C17.18 3.03 14.69 2 12.04 2M12.05 3.67C14.25 3.67 16.31 4.53 17.87 6.09C19.42 7.65 20.28 9.72 20.28 11.92C20.28 16.46 16.58 20.15 12.04 20.15C10.56 20.15 9.11 19.76 7.85 19L7.55 18.83L4.43 19.65L5.26 16.61L5.06 16.29C4.24 15 3.8 13.47 3.8 11.91C3.81 7.37 7.5 3.67 12.05 3.67Z"
$svgTelegram = "M9.78 18.65L10.06 14.42L17.74 7.5C18.08 7.19 17.67 7.04 17.22 7.31L7.74 13.3L3.64 12C2.76 11.75 2.75 11.14 3.84 10.7L19.81 4.54C20.54 4.21 21.24 4.72 20.97 5.84L18.25 18.67C18.05 19.6 17.5 19.82 16.73 19.38L12.58 16.32L10.58 18.25C10.36 18.47 10.17 18.65 9.78 18.65Z"
$svgDiscord  = "M19.27 5.33C17.94 4.71 16.5 4.26 15 4a.09.09 0 0 0-.07.03c-.18.33-.39.76-.53 1.09a16.09 16.09 0 0 0-4.8 0c-.14-.34-.35-.76-.54-1.09-.01-.02-.04-.03-.07-.03-1.5.26-2.93.71-4.27 1.33-.01 0-.02.01-.03.02-2.72 4.07-3.47 8.03-3.1 11.95 0 .02.01.04.03.05 1.8 1.32 3.53 2.12 5.24 2.65.03.01.06 0 .07-.02.4-.55.76-1.13 1.07-1.74.02-.04 0-.08-.04-.09-.57-.22-1.11-.48-1.64-.78-.04-.02-.04-.08-.01-.11.11-.08.22-.17.33-.25.02-.02.05-.02.07-.01 3.44 1.57 7.15 1.57 10.55 0 .02-.01.05-.01.07.01.11.09.22.17.33.26.04.03.04.09-.01.11-.52.31-1.07.56-1.64.78-.04.01-.05.06-.04.09.32.61.68 1.19 1.07 1.74.03.01.06.02.09.01 1.72-.53 3.45-1.33 5.25-2.65.02-.01.03-.03.03-.05.44-4.53-.73-8.46-3.1-11.95-.01-.01-.02-.02-.04-.02zM8.52 14.91c-1.03 0-1.89-.95-1.89-2.12s.84-2.12 1.89-2.12c1.06 0 1.9.96 1.89 2.12 0 1.17-.84 2.12-1.89 2.12zm6.97 0c-1.03 0-1.89-.95-1.89-2.12s.84-2.12 1.89-2.12c1.06 0 1.9.96 1.89 2.12 0 1.17-.83 2.12-1.89 2.12z"
$svgOpenClaw = "M12,2A2,2 0 0,1 14,4C14,4.74 13.6,5.39 13,5.73V7H14A7,7 0 0,1 21,14H22A1,1 0 0,1 23,15V18A1,1 0 0,1 22,19H21V20A2,2 0 0,1 19,22H5A2,2 0 0,1 3,20V19H2A1,1 0 0,1 1,18V15A1,1 0 0,1 2,14H3A7,7 0 0,1 10,7H11V5.73C10.4,5.39 10,4.74 10,4A2,2 0 0,1 12,2M7.5,13A2.5,2.5 0 0,0 5,15.5A2.5,2.5 0 0,0 7.5,18A2.5,2.5 0 0,0 10,15.5A2.5,2.5 0 0,0 7.5,13M16.5,13A2.5,2.5 0 0,0 14,15.5A2.5,2.5 0 0,0 16.5,18A2.5,2.5 0 0,0 19,15.5A2.5,2.5 0 0,0 16.5,13Z"
$svgHermes   = "M12,2A3,3 0 0,0 9,5C9,5.27 9.04,5.53 9.1,5.78C6.67,6.34 5.09,8.5 5,11C3.12,11.36 1.74,12.82 1.3,14.7C0.85,16.63 1.45,18.66 2.87,20.08L3.58,19.37C2.4,18.19 1.9,16.5 2.27,14.92C2.64,13.35 3.82,12.13 5.38,11.83L6,11.71V11C6,8.68 7.5,6.67 9.71,6.13L10.5,5.94L10.15,5.2C10.05,5 10,4.76 10,4.5A2,2 0 0,1 12,2.5A2,2 0 0,1 14,4.5C14,4.76 13.95,5 13.85,5.2L13.5,5.94L14.29,6.13C16.5,6.67 18,8.68 18,11V11.71L18.62,11.83C20.18,12.13 21.36,13.35 21.73,14.92C22.1,16.5 21.6,18.19 20.42,19.37L21.13,20.08C22.55,18.66 23.15,16.63 22.7,14.7C22.26,12.82 20.88,11.36 19,11C18.91,8.5 17.33,6.34 14.9,5.78C14.96,5.53 15,5.27 15,5A3,3 0 0,0 12,2M12,7A5,5 0 0,1 17,12V14A5,5 0 0,1 12,19A5,5 0 0,1 7,14V12A5,5 0 0,1 12,7Z"

$width = 1280
$height = 640

$grid = New-Object System.Windows.Controls.Grid
$grid.Width = $width
$grid.Height = $height

# Fluent Dark Slate gradient background
$bg = New-Object System.Windows.Media.LinearGradientBrush
$bg.StartPoint = New-Object System.Windows.Point(0, 0)
$bg.EndPoint = New-Object System.Windows.Point(1, 1)
$bg.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#0B1120"), 0.0)))
$bg.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#0F172A"), 0.55)))
$bg.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#131C31"), 1.0)))
$grid.Background = $bg

# Ambient glow circles
$glow1 = New-Object System.Windows.Shapes.Ellipse
$glow1.Width = 540; $glow1.Height = 540
$g1Brush = New-Object System.Windows.Media.RadialGradientBrush
$g1Brush.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#263B82F6"), 0.0)))
$g1Brush.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#003B82F6"), 1.0)))
$glow1.Fill = $g1Brush
$glow1.Margin = New-Object System.Windows.Thickness(-150, -120, 0, 0)
$glow1.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Left
$glow1.VerticalAlignment = [System.Windows.VerticalAlignment]::Top
[void]$grid.Children.Add($glow1)

$glow2 = New-Object System.Windows.Shapes.Ellipse
$glow2.Width = 620; $glow2.Height = 620
$g2Brush = New-Object System.Windows.Media.RadialGradientBrush
$g2Brush.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#2025D366"), 0.0)))
$g2Brush.GradientStops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString("#0025D366"), 1.0)))
$glow2.Fill = $g2Brush
$glow2.Margin = New-Object System.Windows.Thickness(0, 0, -120, -160)
$glow2.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
$glow2.VerticalAlignment = [System.Windows.VerticalAlignment]::Bottom
[void]$grid.Children.Add($glow2)

# Two-column layout
$mainCols = New-Object System.Windows.Controls.Grid
$col1 = New-Object System.Windows.Controls.ColumnDefinition; $col1.Width = New-Object System.Windows.GridLength(630)
$col2 = New-Object System.Windows.Controls.ColumnDefinition; $col2.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
[void]$mainCols.ColumnDefinitions.Add($col1)
[void]$mainCols.ColumnDefinitions.Add($col2)
$mainCols.Margin = New-Object System.Windows.Thickness(58, 40, 58, 40)
[void]$grid.Children.Add($mainCols)

# Left Column
$leftStack = New-Object System.Windows.Controls.StackPanel
$leftStack.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
[System.Windows.Controls.Grid]::SetColumn($leftStack, 0)
[void]$mainCols.Children.Add($leftStack)

$brandRow = New-Object System.Windows.Controls.StackPanel
$brandRow.Orientation = [System.Windows.Controls.Orientation]::Horizontal
$brandRow.Margin = New-Object System.Windows.Thickness(0, 0, 0, 16)

$iconBorder = New-Object System.Windows.Controls.Border
$iconBorder.Width = 68; $iconBorder.Height = 68
$iconBorder.CornerRadius = New-Object System.Windows.CornerRadius(18)
$iconBorder.Background = New-Brush "#1E293B"
$iconBorder.BorderBrush = New-Brush "#334155"
$iconBorder.BorderThickness = New-Object System.Windows.Thickness(1.5)
$iconShadow = New-Object System.Windows.Media.Effects.DropShadowEffect
$iconShadow.BlurRadius = 22; $iconShadow.ShadowDepth = 4; $iconShadow.Opacity = 0.55
$iconShadow.Color = [System.Windows.Media.ColorConverter]::ConvertFromString("#3B82F6")
$iconBorder.Effect = $iconShadow

$iconImg = New-Object System.Windows.Controls.Image
$iconImg.Source = New-Object System.Windows.Media.Imaging.BitmapImage(New-Object System.Uri((Resolve-Path "images\icon.png").Path))
$iconImg.Margin = New-Object System.Windows.Thickness(8)
$iconBorder.Child = $iconImg
[void]$brandRow.Children.Add($iconBorder)

$titleText = New-Object System.Windows.Controls.TextBlock
$titleText.Text = "HidaChat"
$titleText.FontSize = 52
$titleText.FontWeight = [System.Windows.FontWeights]::Bold
$titleText.Foreground = New-Brush "#F8FAFC"
$titleText.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
$titleText.Margin = New-Object System.Windows.Thickness(18, 0, 0, 0)
[void]$brandRow.Children.Add($titleText)

# Version pill
$vBadge = New-Object System.Windows.Controls.Border
$vBadge.Background = New-Brush "#1E3A5F"
$vBadge.BorderBrush = New-Brush "#3B82F6"
$vBadge.BorderThickness = New-Object System.Windows.Thickness(1)
$vBadge.CornerRadius = New-Object System.Windows.CornerRadius(12)
$vBadge.Padding = New-Object System.Windows.Thickness(12, 4, 12, 4)
$vBadge.Margin = New-Object System.Windows.Thickness(14, 0, 0, 0)
$vBadge.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
$vText = New-Object System.Windows.Controls.TextBlock
$vText.Text = "v1.6"
$vText.Foreground = New-Brush "#60A5FA"
$vText.FontSize = 15
$vText.FontWeight = [System.Windows.FontWeights]::Bold
$vBadge.Child = $vText
[void]$brandRow.Children.Add($vBadge)
[void]$leftStack.Children.Add($brandRow)

$headline = New-Object System.Windows.Controls.TextBlock
$headline.Text = "Portable Multi-Account Desktop Client for Messaging & AI Agents"
$headline.FontSize = 23
$headline.FontWeight = [System.Windows.FontWeights]::SemiBold
$headline.Foreground = New-Brush "#E2E8F0"
$headline.TextWrapping = [System.Windows.TextWrapping]::Wrap
$headline.Margin = New-Object System.Windows.Thickness(0, 0, 24, 12)
[void]$leftStack.Children.Add($headline)

$subDesc = New-Object System.Windows.Controls.TextBlock
$subDesc.Text = "WhatsApp, Telegram, Discord, OpenClaw & Hermes in one Fluent Design .NET 9 / WebView2 workspace — with built-in translation, Bulk Sender, and Tailscale tsnet."
$subDesc.FontSize = 14
$subDesc.Foreground = New-Brush "#94A3B8"
$subDesc.TextWrapping = [System.Windows.TextWrapping]::Wrap
$subDesc.Margin = New-Object System.Windows.Thickness(0, 0, 30, 18)
[void]$leftStack.Children.Add($subDesc)

# Feature Badges
$badges = New-Object System.Windows.Controls.WrapPanel
$featureList = @(
    @("5 Platforms + AI Agents", "#25D366", "#143326"),
    @("100% Portable (USB/ZIP)", "#38BDF8", "#173347"),
    @("Instant Translation", "#A78BFA", "#2A1F4E"),
    @("Bulk Sender (Excel/CSV)", "#F59E0B", "#3A2A15"),
    @("Tailscale Mesh tsnet", "#60A5FA", "#1E3A5F")
)
foreach ($f in $featureList) {
    $b = New-Object System.Windows.Controls.Border
    $b.Background = New-Brush $f[2]
    $b.BorderBrush = New-Brush $f[1]
    $b.BorderThickness = New-Object System.Windows.Thickness(1)
    $b.CornerRadius = New-Object System.Windows.CornerRadius(14)
    $b.Padding = New-Object System.Windows.Thickness(12, 5, 12, 5)
    $b.Margin = New-Object System.Windows.Thickness(0, 0, 8, 8)
    $t = New-Object System.Windows.Controls.TextBlock
    $t.Text = $f[0]; $t.Foreground = New-Brush $f[1]; $t.FontSize = 12.5; $t.FontWeight = [System.Windows.FontWeights]::SemiBold
    $b.Child = $t
    [void]$badges.Children.Add($b)
}
[void]$leftStack.Children.Add($badges)

# Winget CLI install pill
$wingetBar = New-Object System.Windows.Controls.Border
$wingetBar.Background = New-Brush "#1E293B"
$wingetBar.BorderBrush = New-Brush "#334155"
$wingetBar.BorderThickness = New-Object System.Windows.Thickness(1)
$wingetBar.CornerRadius = New-Object System.Windows.CornerRadius(10)
$wingetBar.Padding = New-Object System.Windows.Thickness(14, 9, 16, 9)
$wingetBar.Margin = New-Object System.Windows.Thickness(0, 12, 0, 0)
$wingetBar.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Left

$wgStack = New-Object System.Windows.Controls.StackPanel
$wgStack.Orientation = [System.Windows.Controls.Orientation]::Horizontal
$wgPrompt = New-Object System.Windows.Controls.TextBlock
$wgPrompt.Text = "PS> "; $wgPrompt.FontFamily = New-Object System.Windows.Media.FontFamily("Consolas"); $wgPrompt.FontSize = 14; $wgPrompt.FontWeight = [System.Windows.FontWeights]::Bold; $wgPrompt.Foreground = New-Brush "#22C55E"
$wgCmd = New-Object System.Windows.Controls.TextBlock
$wgCmd.Text = "winget install hidaba.HidaChat"; $wgCmd.FontFamily = New-Object System.Windows.Media.FontFamily("Consolas"); $wgCmd.FontSize = 14; $wgCmd.Foreground = New-Brush "#F1F5F9"
[void]$wgStack.Children.Add($wgPrompt)
[void]$wgStack.Children.Add($wgCmd)
$wingetBar.Child = $wgStack
[void]$leftStack.Children.Add($wingetBar)

# Right Column: Floating Fluent Dark UI Preview Card
$rightCard = New-Object System.Windows.Controls.Border
[System.Windows.Controls.Grid]::SetColumn($rightCard, 1)
$rightCard.Background = New-Brush "#0F172A"
$rightCard.BorderBrush = New-Brush "#334155"
$rightCard.BorderThickness = New-Object System.Windows.Thickness(1.5)
$rightCard.CornerRadius = New-Object System.Windows.CornerRadius(14)
$rightCard.Height = 460
$rightCard.VerticalAlignment = [System.Windows.VerticalAlignment]::Center

$rcShadow = New-Object System.Windows.Media.Effects.DropShadowEffect
$rcShadow.BlurRadius = 38; $rcShadow.ShadowDepth = 10; $rcShadow.Opacity = 0.65
$rcShadow.Color = [System.Windows.Media.ColorConverter]::ConvertFromString("#000000")
$rightCard.Effect = $rcShadow

$cardGrid = New-Object System.Windows.Controls.Grid
$r0 = New-Object System.Windows.Controls.RowDefinition; $r0.Height = New-Object System.Windows.GridLength(38)
$r1 = New-Object System.Windows.Controls.RowDefinition; $r1.Height = New-Object System.Windows.GridLength(44)
$r2 = New-Object System.Windows.Controls.RowDefinition; $r2.Height = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
[void]$cardGrid.RowDefinitions.Add($r0)
[void]$cardGrid.RowDefinitions.Add($r1)
[void]$cardGrid.RowDefinitions.Add($r2)
$rightCard.Child = $cardGrid

# Mini Titlebar
$miniTitle = New-Object System.Windows.Controls.Border
$miniTitle.Background = New-Brush "#1E293B"
$miniTitle.CornerRadius = New-Object System.Windows.CornerRadius(14, 14, 0, 0)
$miniTitle.BorderBrush = New-Brush "#334155"
$miniTitle.BorderThickness = New-Object System.Windows.Thickness(0, 0, 0, 1)
$miniTitle.Padding = New-Object System.Windows.Thickness(14, 0, 14, 0)
[System.Windows.Controls.Grid]::SetRow($miniTitle, 0)
[void]$cardGrid.Children.Add($miniTitle)

$mtGrid = New-Object System.Windows.Controls.Grid
$mtLeft = New-Object System.Windows.Controls.StackPanel; $mtLeft.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $mtLeft.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
$mtIcon = New-Object System.Windows.Controls.Image
$mtIcon.Source = New-Object System.Windows.Media.Imaging.BitmapImage(New-Object System.Uri((Resolve-Path "images\icon.png").Path))
$mtIcon.Width = 16; $mtIcon.Height = 16; $mtIcon.Margin = New-Object System.Windows.Thickness(0, 0, 8, 0)
$mtName = New-Object System.Windows.Controls.TextBlock; $mtName.Text = "HidaChat"; $mtName.Foreground = New-Brush "#F1F5F9"; $mtName.FontSize = 13; $mtName.FontWeight = [System.Windows.FontWeights]::SemiBold; $mtName.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
[void]$mtLeft.Children.Add($mtIcon); [void]$mtLeft.Children.Add($mtName)
[void]$mtGrid.Children.Add($mtLeft)

$mtRight = New-Object System.Windows.Controls.TextBlock
$mtRight.Text = "v1.6.18-beta   —   □   ✕"
$mtRight.Foreground = New-Brush "#64748B"; $mtRight.FontSize = 11.5; $mtRight.FontWeight = [System.Windows.FontWeights]::SemiBold
$mtRight.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right; $mtRight.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
[void]$mtGrid.Children.Add($mtRight)
$miniTitle.Child = $mtGrid

# 5-Platform Fluent Tab Strip
$tabStrip = New-Object System.Windows.Controls.Border
$tabStrip.Background = New-Brush "#0F172A"
$tabStrip.BorderBrush = New-Brush "#334155"
$tabStrip.BorderThickness = New-Object System.Windows.Thickness(0, 0, 0, 1)
$tabStrip.Padding = New-Object System.Windows.Thickness(10, 6, 10, 6)
[System.Windows.Controls.Grid]::SetRow($tabStrip, 1)
[void]$cardGrid.Children.Add($tabStrip)

$tabsRow = New-Object System.Windows.Controls.StackPanel
$tabsRow.Orientation = [System.Windows.Controls.Orientation]::Horizontal
$tabsRow.VerticalAlignment = [System.Windows.VerticalAlignment]::Center

$miniTabs = @(
    @("WhatsApp", $svgWhatsApp, "#25D366", $true),
    @("Telegram", $svgTelegram, "#24A1DE", $false),
    @("Discord",  $svgDiscord,  "#5865F2", $false),
    @("OpenClaw", $svgOpenClaw, "#FF5722", $false),
    @("Hermes",   $svgHermes,   "#00B0FF", $false)
)
foreach ($mt in $miniTabs) {
    $pill = New-Object System.Windows.Controls.Border
    $pill.CornerRadius = New-Object System.Windows.CornerRadius(12)
    $pill.Padding = New-Object System.Windows.Thickness(9, 4, 9, 4)
    $pill.Margin = New-Object System.Windows.Thickness(0, 0, 5, 0)
    $pill.Background = if ($mt[3]) { New-Brush "#1E3A5F" } else { [System.Windows.Media.Brushes]::Transparent }
    $sp = New-Object System.Windows.Controls.StackPanel; $sp.Orientation = [System.Windows.Controls.Orientation]::Horizontal
    $ic = New-SvgIcon $mt[1] $mt[2] 12; $ic.Margin = New-Object System.Windows.Thickness(0, 0, 5, 0)
    $lb = New-Object System.Windows.Controls.TextBlock; $lb.Text = $mt[0]; $lb.FontSize = 11.5; $lb.FontWeight = [System.Windows.FontWeights]::SemiBold
    $lb.Foreground = if ($mt[3]) { New-Brush "#60A5FA" } else { New-Brush "#94A3B8" }
    [void]$sp.Children.Add($ic); [void]$sp.Children.Add($lb)
    $pill.Child = $sp
    [void]$tabsRow.Children.Add($pill)
}
$tabStrip.Child = $tabsRow

# Chat + Translation Preview Body
$cardBody = New-Object System.Windows.Controls.StackPanel
$cardBody.Margin = New-Object System.Windows.Thickness(18, 18, 18, 18)
[System.Windows.Controls.Grid]::SetRow($cardBody, 2)
[void]$cardGrid.Children.Add($cardBody)

# Incoming message
$msg1 = New-Object System.Windows.Controls.Border
$msg1.Background = New-Brush "#1E293B"
$msg1.BorderBrush = New-Brush "#334155"; $msg1.BorderThickness = New-Object System.Windows.Thickness(1)
$msg1.CornerRadius = New-Object System.Windows.CornerRadius(10)
$msg1.Padding = New-Object System.Windows.Thickness(13, 10, 13, 10)
$msg1.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Left
$msg1.MaxWidth = 390
$msg1.Margin = New-Object System.Windows.Thickness(0, 0, 0, 10)

$m1Stack = New-Object System.Windows.Controls.StackPanel
$m1Sender = New-Object System.Windows.Controls.TextBlock
$m1Sender.Text = "Alexander (Berlin)"; $m1Sender.Foreground = New-Brush "#38BDF8"; $m1Sender.FontSize = 11.5; $m1Sender.FontWeight = [System.Windows.FontWeights]::SemiBold
$m1Body = New-Object System.Windows.Controls.TextBlock
$m1Body.Text = "Guten Morgen! Hast du das neue v1.6 Release schon getestet?"; $m1Body.Foreground = New-Brush "#F1F5F9"; $m1Body.FontSize = 12.5; $m1Body.TextWrapping = [System.Windows.TextWrapping]::Wrap; $m1Body.Margin = New-Object System.Windows.Thickness(0, 3, 0, 0)
[void]$m1Stack.Children.Add($m1Sender); [void]$m1Stack.Children.Add($m1Body)
$msg1.Child = $m1Stack
[void]$cardBody.Children.Add($msg1)

# Inline translation box
$transBox = New-Object System.Windows.Controls.Border
$transBox.Background = New-Brush "#143326"
$transBox.BorderBrush = New-Brush "#22C55E"
$transBox.BorderThickness = New-Object System.Windows.Thickness(3, 0, 0, 0)
$transBox.CornerRadius = New-Object System.Windows.CornerRadius(0, 8, 8, 0)
$transBox.Padding = New-Object System.Windows.Thickness(11, 7, 11, 7)
$transBox.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Left
$transBox.MaxWidth = 390
$transBox.Margin = New-Object System.Windows.Thickness(12, -4, 0, 16)
$tbText = New-Object System.Windows.Controls.TextBlock
$tbText.Text = "Translated (EN): Good morning! Have you tested the new v1.6 release yet?"
$tbText.Foreground = New-Brush "#86EFAC"; $tbText.FontSize = 11.5; $tbText.TextWrapping = [System.Windows.TextWrapping]::Wrap
$transBox.Child = $tbText
[void]$cardBody.Children.Add($transBox)

# Outgoing message
$msg2 = New-Object System.Windows.Controls.Border
$msg2.Background = New-Brush "#1E3A5F"
$msg2.BorderBrush = New-Brush "#3B82F6"; $msg2.BorderThickness = New-Object System.Windows.Thickness(1)
$msg2.CornerRadius = New-Object System.Windows.CornerRadius(10)
$msg2.Padding = New-Object System.Windows.Thickness(13, 10, 13, 10)
$msg2.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
$msg2.MaxWidth = 380
$msg2.Margin = New-Object System.Windows.Thickness(0, 0, 0, 14)
$m2Body = New-Object System.Windows.Controls.TextBlock
$m2Body.Text = "Yes! Installed via winget in 5 seconds — WhatsApp, Telegram, Discord, OpenClaw & Hermes all run smoothly."
$m2Body.Foreground = New-Brush "#F1F5F9"; $m2Body.FontSize = 12.5; $m2Body.TextWrapping = [System.Windows.TextWrapping]::Wrap
$msg2.Child = $m2Body
[void]$cardBody.Children.Add($msg2)

# Status chip at bottom
$aiChip = New-Object System.Windows.Controls.Border
$aiChip.Background = New-Brush "#1E293B"
$aiChip.BorderBrush = New-Brush "#334155"; $aiChip.BorderThickness = New-Object System.Windows.Thickness(1)
$aiChip.CornerRadius = New-Object System.Windows.CornerRadius(8)
$aiChip.Padding = New-Object System.Windows.Thickness(12, 7, 12, 7)
$aiChip.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Left
$aiText = New-Object System.Windows.Controls.TextBlock
$aiText.Text = "● Tailscale tsnet connected  •  Portable lock active (data/.lock)"
$aiText.Foreground = New-Brush "#94A3B8"; $aiText.FontSize = 11.5
$aiChip.Child = $aiText
[void]$cardBody.Children.Add($aiChip)

[void]$mainCols.Children.Add($rightCard)

# Measure, arrange, and render to PNG
$size = New-Object System.Windows.Size($width, $height)
$grid.Measure($size)
$grid.Arrange((New-Object System.Windows.Rect(0, 0, $width, $height)))
$grid.UpdateLayout()

$renderTarget = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($width, $height, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
$renderTarget.Render($grid)

$encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
$encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($renderTarget))

$outPath = Join-Path (Get-Location) "images\social_preview.png"
$fileStream = New-Object System.IO.FileStream($outPath, [System.IO.FileMode]::Create)
$encoder.Save($fileStream)
$fileStream.Close()

Write-Host "Social preview banner generated successfully: $outPath"
