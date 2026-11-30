using System.Diagnostics;
using IOPath = System.IO.Path;
using File = System.IO.File;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace ProjectEcho.App;

/// <summary>
/// Setup guide for local recognition, written for people who rarely configure software: what the two files are,
/// that the complete package already has them, and otherwise numbered steps with drawn pictures of what to click.
/// Only an explicit click on an official link opens a browser.
/// </summary>
internal sealed class AsrSetupHelpWindow : Window
{
    private const string ReleasesUrl = "https://github.com/ggml-org/whisper.cpp/releases/tag/b5130";
    private const string ModelsUrl = "https://huggingface.co/ggerganov/whisper.cpp/tree/main";
    private readonly string language = UiText.Language;
    private readonly bool bundled;
    private readonly TextBlock linkStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0), FontSize = 12 };
    internal TabControl TopicTabs { get; } = new();
    internal ScrollViewer HelpScroller => (ScrollViewer)((TabItem)TopicTabs.SelectedItem).Content;
    internal Button CloseButton { get; } = new();
    internal Action<string> OpenLink { get; set; } = static url =>
    {
        using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    };

    private static readonly Geometry FileGeometry = Geometry.Parse("M 6,3 H 14 L 19,8 V 21 H 6 Z M 14,3 V 8 H 19");
    private static readonly Geometry ZipGeometry = Geometry.Parse("M 6,3 H 18 V 21 H 6 Z M 12,3 V 5 M 12,7 V 9 M 12,11 V 13 M 10.5,15 H 13.5 V 18 H 10.5 Z");
    private static readonly Geometry MicGeometry = Geometry.Parse("M 12,3 A 3,3 0 0 1 15,6 V 11 A 3,3 0 0 1 9,11 V 6 A 3,3 0 0 1 12,3 M 6,11 A 6,6 0 0 0 18,11 M 12,17 V 21 M 9,21 H 15");
    private static readonly Geometry GearGeometry = Geometry.Parse("M 12,8 A 4,4 0 1 1 11.99,8 M 12,2.5 V 5.5 M 12,18.5 V 21.5 M 2.5,12 H 5.5 M 18.5,12 H 21.5 M 5.3,5.3 L 7.4,7.4 M 16.6,16.6 L 18.7,18.7 M 5.3,18.7 L 7.4,16.6 M 16.6,7.4 L 18.7,5.3");
    private static readonly Geometry BookGeometry = Geometry.Parse("M 4,5 C 7,4 10,4.5 12,6 C 14,4.5 17,4 20,5 V 19 C 17,18 14,18.5 12,20 C 10,18.5 7,18 4,19 Z M 12,6 V 20");
    private static readonly Geometry BubbleGeometry = Geometry.Parse("M 4,5 H 20 V 16 H 10 L 6,20 V 16 H 4 Z M 8,9.5 H 16 M 8,12.5 H 13");
    private static readonly Geometry DownloadGeometry = Geometry.Parse("M 12,4 V 15 M 7,10.5 L 12,15.5 L 17,10.5 M 5,20 H 19");
    private static readonly Geometry CrossGeometry = Geometry.Parse("M 7,7 L 17,17 M 17,7 L 7,17");

    /// <param name="bundledPackage">For the WPF checks only: draw the guide as for the complete package (true) or without one (false).</param>
    internal AsrSetupHelpWindow(int selectedTopic = 0, bool? bundledPackage = null)
    {
        bundled = bundledPackage ?? File.Exists(IOPath.Combine(AppContext.BaseDirectory, "bundled-whisper.json"));
        Title = T("本地识别 · 配置教程", "本機辨識 · 設定教學", "Local transcription · Setup guide");
        AutomationProperties.SetName(this, Title);
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        double availableWidth = Math.Max(1, SystemParameters.WorkArea.Width - 40);
        double availableHeight = Math.Max(1, SystemParameters.WorkArea.Height - 40);
        Width = MinWidth = Math.Min(800, availableWidth);
        Height = MinHeight = Math.Min(760, availableHeight);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false; UseLayoutRounding = true;
        SetResourceReference(ForegroundProperty, "TextBrush");
        SetResourceReference(FontFamilyProperty, "AppFontFamily");
        FontSize = 13;
        Ui.TrackKeyboardMode(this);

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Title row: drag anywhere on it; the cross closes like the footer button.
        var header = new DockPanel { LastChildFill = true, Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 10) };
        var cross = new Button { Style = (Style)Application.Current.FindResource("IconButton"), ToolTip = T("关闭", "關閉", "Close") };
        cross.Content = new Path { Data = (Geometry)Application.Current.FindResource("IconClose"), Style = (Style)Application.Current.FindResource("Icon"), Width = 11, Height = 11 };
        AutomationProperties.SetName(cross, T("关闭", "關閉", "Close"));
        cross.Click += (_, _) => Close();
        DockPanel.SetDock(cross, Dock.Right); header.Children.Add(cross);
        header.Children.Add(new TextBlock { Text = Title, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        layout.Children.Add(header);

        var intro = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        intro.Children.Add(Paragraph(T(
            "本地识别会在你自己的电脑上把录音变成文字，录音和文字都不会上传。它要用到两样东西：识别程序负责干活，模型文件负责听懂说话。",
            "本機辨識會在你自己的電腦上把錄音變成文字，錄音和文字都不會上傳。它要用到兩樣東西：辨識程式負責工作，模型檔案負責聽懂說話。",
            "Local transcription turns a recording into text on your own computer; nothing is uploaded. It needs two things: the engine does the work, and the model file understands speech."), 0));
        intro.Children.Add(FlowPicture());
        Grid.SetRow(intro, 1); layout.Children.Add(intro);

        TopicTabs.Items.Add(new TabItem { Header = T("① 识别程序", "① 辨識程式", "① Engine"), Content = CreatePage(BuildEnginePage()) });
        TopicTabs.Items.Add(new TabItem { Header = T("② 模型文件", "② 模型檔案", "② Model"), Content = CreatePage(BuildModelPage()) });
        TopicTabs.SelectedIndex = selectedTopic == 1 ? 1 : 0;
        AutomationProperties.SetName(TopicTabs, T("配置教程主题", "設定教學主題", "Setup guide topics"));
        Grid.SetRow(TopicTabs, 2); layout.Children.Add(TopicTabs);

        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        linkStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        linkStatus.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(linkStatus);
        CloseButton.Content = T("关闭", "關閉", "Close"); CloseButton.IsCancel = true; CloseButton.IsDefault = true;
        CloseButton.MinWidth = 84; CloseButton.MinHeight = 32; CloseButton.Margin = new Thickness(0);
        CloseButton.HorizontalAlignment = HorizontalAlignment.Right;
        CloseButton.Click += (_, _) => Close();
        Grid.SetColumn(CloseButton, 1); footer.Children.Add(CloseButton);
        Grid.SetRow(footer, 3); layout.Children.Add(footer);

        var card = new Border
        {
            Child = layout, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(22, 16, 16, 16),
            Margin = new Thickness(18, 12, 18, 24), SnapsToDevicePixels = true,
            Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 6, Direction = 270, Opacity = 0.24, Color = Colors.Black }
        };
        card.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        var root = new Grid(); root.Children.Add(card);
        Content = root;
    }

    private static ScrollViewer CreatePage(StackPanel panel) => new()
    {
        Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(2, 6, 12, 8),
        CanContentScroll = false, Focusable = false
    };

    private StackPanel BuildEnginePage()
    {
        var page = new StackPanel();
        if (bundled)
        {
            page.Children.Add(Note(T("完整版已经自带识别程序，通常什么都不用做。",
                "完整版已經內建辨識程式，通常什麼都不用做。",
                "The complete package already includes the engine. Usually there is nothing to do."),
                T("打开「识别与导入」页，「引擎」一栏已经自动填好，像下图这样。直接点「开始 / 重试本地识别」就可以。",
                "開啟「辨識與匯入」頁，「引擎」一欄已經自動填好，像下圖這樣。直接點「開始 / 重試本地識別」就可以。",
                "On the Recognize & import page, the Engine row is already filled in, as below. Just click Start / retry local transcription."), NoteKind.Good));
            page.Children.Add(Picture(SettingsRowPicture(T("引擎", "引擎", "Engine"), @"…\ProjectEcho\Tools\whisper-cpu\whisper-cli.exe",
                T("选择 whisper-cli.exe…", "選擇 whisper-cli.exe…", "Choose whisper-cli.exe…"), highlightButton: false),
                T("示意：已经配好的「引擎」一栏", "示意：已經設定好的「引擎」一欄", "Picture: an Engine row that is already set up")));
        }
        else
            page.Children.Add(Note(T("这个版本没有附带识别程序，需要下载一次。", "這個版本沒有附帶辨識程式，需要下載一次。",
                "This version does not include the engine. Download it once."),
                T("照下面「方法二」做，大约 5 分钟。", "照下面「方法二」做，大約 5 分鐘。", "Follow Method 2 below; it takes about five minutes."), NoteKind.Tip));

        Section(page, T("什么时候需要自己设置？", "什麼時候需要自己設定？", "When do you need to set it yourself?"));
        Bullets(page,
            T("「引擎」一栏显示「未配置程序」。", "「引擎」一欄顯示「未配置程序」。", "The Engine row says No executable configured."),
            T("移动过 ProjectEcho 文件夹以后，提示找不到程序。", "移動過 ProjectEcho 資料夾以後，提示找不到程式。", "After moving the ProjectEcho folder, it says the engine cannot be found."),
            T("想换成自己下载的其他版本。", "想換成自己下載的其他版本。", "You want to use another version you downloaded."));

        Section(page, T("方法一：重新选回完整版自带的程序", "方法一：重新選回完整版內建的程式", "Method 1: Choose the engine that comes with the complete package"));
        Step(page, 1, T("在「识别与导入」页，点「引擎」一栏右边的「选择 whisper-cli.exe…」。",
            "在「辨識與匯入」頁，點「引擎」一欄右邊的「選擇 whisper-cli.exe…」。",
            "On the Recognize & import page, click Choose whisper-cli.exe… in the Engine row."),
            Picture(SettingsRowPicture(T("引擎", "引擎", "Engine"), T("未配置程序", "未配置程序", "No executable configured"),
                T("选择 whisper-cli.exe…", "選擇 whisper-cli.exe…", "Choose whisper-cli.exe…"), highlightButton: true),
                T("示意：点亮框里的按钮", "示意：點亮框裡的按鈕", "Picture: click the highlighted button")));
        Step(page, 2, T("在弹出的窗口里，依次打开 ProjectEcho 所在的文件夹 → Tools → whisper-cpu。",
            "在彈出的視窗裡，依序開啟 ProjectEcho 所在的資料夾 → Tools → whisper-cpu。",
            "In the window that opens, go to the ProjectEcho folder → Tools → whisper-cpu."));
        Step(page, 3, T("选中 whisper-cli.exe，点「打开」。旁边的其他文件不要动。",
            "選取 whisper-cli.exe，點「開啟」。旁邊的其他檔案不要動。",
            "Select whisper-cli.exe and click Open. Leave the other files alone."),
            Picture(FilePickerPicture(["ProjectEcho", "Tools", "whisper-cpu"],
                (FileGeometry, "whisper-cli.exe", T("选这个", "選這個", "Choose this"), Mark.Good),
                (FileGeometry, T("其他 .dll 文件", "其他 .dll 檔案", "Other .dll files"), T("不用动", "不用動", "Leave as is"), Mark.Faded)),
                T("示意：选择文件的窗口", "示意：選擇檔案的視窗", "Picture: the file window")));

        Section(page, T("方法二：自己下载（只在没有附带程序时需要）", "方法二：自己下載（只在沒有附帶程式時需要）", "Method 2: Download it yourself (only without a bundled engine)"));
        Step(page, 1, T("点下面的按钮，浏览器会打开官方下载页（GitHub 网站）。",
            "點下面的按鈕，瀏覽器會開啟官方下載頁（GitHub 網站）。",
            "Click the button below. Your browser opens the official download page on GitHub."));
        Link(page, T("打开识别程序下载页", "開啟辨識程式下載頁", "Open the engine download page"), OfficialPage.Releases);
        Step(page, 2, T("把网页往下翻，找到「Assets」，点 whisper-bin-x64.zip 下载。名字不一样的不要选。",
            "把網頁往下捲，找到「Assets」，點 whisper-bin-x64.zip 下載。名稱不一樣的不要選。",
            "Scroll down to Assets and click whisper-bin-x64.zip to download it. Do not pick files with other names."),
            Picture(DownloadListPicture("Assets",
                (ZipGeometry, "whisper-bin-x64.zip", T("选这个", "選這個", "Choose this"), Mark.Good),
                (ZipGeometry, "whisper-bin-Win32.zip", T("32 位旧电脑用，不要选", "32 位元舊電腦用，不要選", "For old 32-bit PCs, skip"), Mark.Bad),
                (ZipGeometry, "Source code (zip)", T("源代码，不要选", "原始碼，不要選", "Source code, skip"), Mark.Bad)),
                T("示意：下载页上的文件列表", "示意：下載頁上的檔案清單", "Picture: the file list on the download page")));
        Step(page, 3, T("下载好以后，在这个压缩包上点右键，选「全部解压缩…」，放到一个不会被删掉的文件夹，例如「文档」里的 Whisper 文件夹。",
            "下載好以後，在這個壓縮檔上按右鍵，選「全部解壓縮…」，放到一個不會被刪掉的資料夾，例如「文件」裡的 Whisper 資料夾。",
            "When it has downloaded, right-click the ZIP file, choose Extract All…, and pick a folder you will keep, such as a Whisper folder in Documents."),
            Picture(ContextMenuPicture("whisper-bin-x64.zip", T("打开", "開啟", "Open"), T("全部解压缩…", "全部解壓縮…", "Extract All…"), T("复制", "複製", "Copy")),
                T("示意：右键菜单", "示意：右鍵選單", "Picture: the right-click menu")));
        Step(page, 4, T("回到 ProjectEcho，点「选择 whisper-cli.exe…」，打开刚才解压出来的文件夹 → Release，选中 whisper-cli.exe。",
            "回到 ProjectEcho，點「選擇 whisper-cli.exe…」，開啟剛才解壓縮出來的資料夾 → Release，選取 whisper-cli.exe。",
            "Back in ProjectEcho, click Choose whisper-cli.exe…, open the extracted folder → Release, and select whisper-cli.exe."));
        page.Children.Add(Note(T("整个文件夹要放在一起", "整個資料夾要放在一起", "Keep the whole folder together"),
            T("不要只复制 whisper-cli.exe，也不要直接在压缩包里打开它，否则程序会缺文件。",
            "不要只複製 whisper-cli.exe，也不要直接在壓縮檔裡開啟它，否則程式會缺檔案。",
            "Do not copy whisper-cli.exe on its own or open it inside the ZIP; the engine would miss files it needs."), NoteKind.Warn));

        Section(page, T("「识别硬件」选哪个？", "「識別硬體」選哪個？", "Recognition hardware: which one?"));
        page.Children.Add(Picture(SegmentedPicture(1, T("CPU（兼容模式）", "CPU（相容模式）", "CPU (compatibility)"),
            T("自动（允许 CPU）", "自動（允許 CPU）", "Automatic (allows CPU)"), T("Vulkan（AMD / Intel / NVIDIA）", "Vulkan（AMD / Intel / NVIDIA）", "Vulkan (AMD / Intel / NVIDIA)")),
            T("示意：不确定就选第一个", "示意：不確定就選第一個", "Picture: when unsure, choose the first")));
        Bullets(page,
            T("不确定就选「CPU」，所有电脑都能用。", "不確定就選「CPU」，所有電腦都能用。", "When unsure, choose CPU. It works on every computer."),
            T("电脑有独立显卡、又想快一些，可以试「Vulkan」。完整版会自动换成显卡用的程序；自己下载的普通版本只能用 CPU。",
              "電腦有獨立顯示卡、又想快一些，可以試「Vulkan」。完整版會自動換成顯示卡用的程式；自己下載的普通版本只能用 CPU。",
              "With a dedicated graphics card you can try Vulkan for more speed. The complete package switches to its graphics engine by itself; a version you downloaded yourself uses CPU only."),
            T("用 Vulkan 识别失败时，改回「CPU」再点一次开始就行。", "用 Vulkan 辨識失敗時，改回「CPU」再點一次開始就行。", "If Vulkan fails, switch back to CPU and start again."),
            T("「CPU 线程」保持 2，「GPU 设备编号」保持 0，不用改。", "「CPU 執行緒」保持 2，「GPU 裝置編號」保持 0，不用改。", "Leave CPU threads at 2 and GPU device index at 0."));

        Section(page, T("遇到问题怎么办", "遇到問題怎麼辦", "If something goes wrong"));
        Question(page, T("提示找不到程序", "提示找不到程式", "It says the engine cannot be found"),
            T("多半是移动过文件夹。照「方法一」重新选一次 whisper-cli.exe。", "多半是移動過資料夾。照「方法一」重新選一次 whisper-cli.exe。",
            "The folder was probably moved. Choose whisper-cli.exe again as in Method 1."));
        Question(page, T("提示缺少 DLL，或者程序打不开", "提示缺少 DLL，或者程式打不開", "It reports a missing DLL or will not start"),
            T("把下载的压缩包重新「全部解压缩」一次，整个文件夹放在一起，再重新选择 whisper-cli.exe。",
            "把下載的壓縮檔重新「全部解壓縮」一次，整個資料夾放在一起，再重新選擇 whisper-cli.exe。",
            "Extract the downloaded ZIP again, keep the whole folder together, and choose whisper-cli.exe again."));
        Question(page, T("识别很慢", "辨識很慢", "Recognition is slow"),
            T("用 CPU 识别长录音需要一些时间，可以先拿一段短录音试。电脑有独立显卡时可以试 Vulkan，或在「模型文件」页换一个小一点的模型。",
            "用 CPU 辨識長錄音需要一些時間，可以先拿一段短錄音試。電腦有獨立顯示卡時可以試 Vulkan，或在「模型檔案」頁換一個小一點的模型。",
            "Long recordings take a while on CPU; try a short one first. With a dedicated graphics card try Vulkan, or pick a smaller model on the Model tab."));
        return page;
    }

    private StackPanel BuildModelPage()
    {
        var page = new StackPanel();
        if (bundled)
        {
            page.Children.Add(Note(T("完整版已经自带多语言模型（base），通常什么都不用做。", "完整版已經內建多語言模型（base），通常什麼都不用做。",
                "The complete package already includes the multilingual base model. Usually there is nothing to do."),
                T("「模型」一栏已经填好，能识别中文、英文和中英混合。想更准时，再看下面的「换一个更大的模型」。",
                "「模型」一欄已經填好，能辨識中文、英文和中英混合。想更準時，再看下面的「換一個更大的模型」。",
                "The Model row is already filled in and handles Chinese, English and a mix of both. For better accuracy, see Use a larger model below."), NoteKind.Good));
            page.Children.Add(Picture(SettingsRowPicture(T("模型", "模型", "Model"), @"…\ProjectEcho\Models\ggml-base.bin",
                T("选择本地模型…", "選擇本地模型…", "Choose local model…"), highlightButton: false),
                T("示意：已经配好的「模型」一栏", "示意：已經設定好的「模型」一欄", "Picture: a Model row that is already set up")));
        }

        Section(page, T("模型是什么？", "模型是什麼？", "What is a model?"));
        Paragraph(page, T("模型是一个名字以 .bin 结尾的大文件，相当于识别程序的「大脑」。它不用安装，只要在 ProjectEcho 里选中。模型越大一般越准，也越慢、越占内存。",
            "模型是一個名稱以 .bin 結尾的大檔案，相當於辨識程式的「大腦」。它不用安裝，只要在 ProjectEcho 裡選取。模型越大一般越準，也越慢、越佔記憶體。",
            "A model is a large file whose name ends in .bin: the engine's \"brain\". It needs no installation; you only choose it in ProjectEcho. Larger models are usually more accurate, but slower and need more memory."));

        Section(page, T("换一个更大的模型", "換一個更大的模型", "Use a larger model"));
        page.Children.Add(Picture(ModelTablePicture(),
            T("示意：常用的四个模型（从上到下越来越大）", "示意：常用的四個模型（從上到下越來越大）", "Picture: four common models, from small to large")));
        page.Children.Add(Note(T("名字里带 .en 的只认英文", "名稱裡帶 .en 的只認英文", "Names with .en are English-only"),
            T("例如 ggml-small.en.bin。中文或中英混合的会议，不要选这种。", "例如 ggml-small.en.bin。中文或中英混合的會議，不要選這種。",
            "For example ggml-small.en.bin. Do not choose these for Chinese or mixed-language meetings."), NoteKind.Warn));

        Section(page, T("下载并选择模型", "下載並選擇模型", "Download and choose a model"));
        Step(page, 1, T("点下面的按钮，浏览器会打开官方模型页（Hugging Face 网站）。",
            "點下面的按鈕，瀏覽器會開啟官方模型頁（Hugging Face 網站）。",
            "Click the button below. Your browser opens the official model page on Hugging Face."));
        Link(page, T("打开模型下载页", "開啟模型下載頁", "Open the model download page"), OfficialPage.Models);
        Step(page, 2, T("在文件列表里找到想要的文件（例如 ggml-small.bin），点它右边的下载箭头。",
            "在檔案清單裡找到想要的檔案（例如 ggml-small.bin），點它右邊的下載箭頭。",
            "Find the file you want in the list (for example ggml-small.bin) and click the download arrow on its right."),
            Picture(DownloadListPicture("Files",
                (FileGeometry, "ggml-small.bin", T("点右边的箭头下载", "點右邊的箭頭下載", "Click the arrow to download"), Mark.Good),
                (FileGeometry, "ggml-small.en.bin", T("只认英文，不要选", "只認英文，不要選", "English-only, skip"), Mark.Bad)),
                T("示意：模型页上的文件列表", "示意：模型頁上的檔案清單", "Picture: the file list on the model page")));
        Step(page, 3, T("等浏览器显示下载完成，把文件放到一个固定的文件夹，例如「文档」里的 Whisper\\models。",
            "等瀏覽器顯示下載完成，把檔案放到一個固定的資料夾，例如「文件」裡的 Whisper\\models。",
            "Wait until the browser says the download is complete, then keep the file in a fixed folder, such as Whisper\\models in Documents."));
        Step(page, 4, T("回到 ProjectEcho，点「模型」一栏右边的「选择本地模型…」，选中这个 .bin 文件。",
            "回到 ProjectEcho，點「模型」一欄右邊的「選擇本地模型…」，選取這個 .bin 檔案。",
            "Back in ProjectEcho, click Choose local model… in the Model row and select the .bin file."),
            Picture(SettingsRowPicture(T("模型", "模型", "Model"), T("未配置模型", "未配置模型", "No model configured"),
                T("选择本地模型…", "選擇本地模型…", "Choose local model…"), highlightButton: true),
                T("示意：点亮框里的按钮", "示意：點亮框裡的按鈕", "Picture: click the highlighted button")));
        Step(page, 5, T("勾选下面那一行「我已核对该程序和模型来源可信……」，就可以开始识别了。",
            "勾選下面那一行「我已核對該程序和模型來源可信……」，就可以開始辨識了。",
            "Tick the line below it that confirms the engine and model come from a source you trust. Then you can start."));
        page.Children.Add(Note(T("还没下载完的文件不能用", "還沒下載完的檔案不能用", "Unfinished downloads cannot be used"),
            T("下载中的文件名会以 .crdownload 或 .part 结尾，等它变成 .bin 再选。",
            "下載中的檔名會以 .crdownload 或 .part 結尾，等它變成 .bin 再選。",
            "While downloading, the name ends in .crdownload or .part. Wait until it ends in .bin."), NoteKind.Tip));

        Section(page, T("语言和识别提示词", "語言和辨識提示詞", "Language and prompt"));
        Bullets(page,
            T("「语言」：中文会议选「中文」；中英混合或不确定，选「自动」。", "「語言」：中文會議選「中文」；中英混合或不確定，選「自動」。",
              "Language: choose Chinese for Chinese meetings; Auto for mixed or unknown languages."),
            T("「识别提示词」可以不填。想让公司名、人名、专业词写得更准，就写几个会议里会出现的词，用逗号隔开，例如：腾讯, 0700.HK, 毛利率, EBITDA。",
              "「辨識提示詞」可以不填。想讓公司名稱、人名、專業詞寫得更準，就寫幾個會議裡會出現的詞，用逗號隔開，例如：騰訊, 0700.HK, 毛利率, EBITDA。",
              "The prompt is optional. To help with company names, people's names and terms, list a few words that will come up, separated by commas, for example: Tencent, 0700.HK, gross margin, EBITDA."));

        Section(page, T("遇到问题怎么办", "遇到問題怎麼辦", "If something goes wrong"));
        Question(page, T("提示找不到模型", "提示找不到模型", "It says the model cannot be found"),
            T("模型文件可能被移动或删除了。点「选择本地模型…」重新选一次。", "模型檔案可能被移動或刪除了。點「選擇本地模型…」重新選一次。",
            "The model file was probably moved or deleted. Click Choose local model… and choose it again."));
        Question(page, T("提示模型无法加载", "提示模型無法載入", "It says the model cannot be loaded"),
            T("文件可能没下载完整，或者不是 ggml 开头的 .bin 文件。重新下载一次。", "檔案可能沒下載完整，或者不是 ggml 開頭的 .bin 檔案。重新下載一次。",
            "The download may be incomplete, or the file is not a ggml … .bin model. Download it again."));
        Question(page, T("中文被识别成英文", "中文被辨識成英文", "Chinese comes out as English"),
            T("确认模型名字里没有 .en，再把「语言」改成「中文」。", "確認模型名稱裡沒有 .en，再把「語言」改成「中文」。",
            "Check that the model name has no .en, then set Language to Chinese."));
        Question(page, T("很慢，或者提示内存不足", "很慢，或者提示記憶體不足", "Slow, or out of memory"),
            T("换一个小一点的模型（base 或 small）。", "換一個小一點的模型（base 或 small）。", "Use a smaller model (base or small)."));
        return page;
    }

    // —— Text blocks ——

    private void Section(Panel page, string text)
    {
        var heading = new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 15.5, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, page.Children.Count == 0 ? 0 : 20, 0, 8)
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush"); page.Children.Add(heading);
    }

    private static TextBlock Paragraph(string text, double bottom = 10)
    {
        var paragraph = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new Thickness(0, 0, 0, bottom) };
        paragraph.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return paragraph;
    }

    private static void Paragraph(Panel page, string text) => page.Children.Add(Paragraph(text));

    private static void Bullets(Panel page, params string[] lines)
    {
        foreach (string line in lines)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var dot = new Ellipse { Width = 5, Height = 5, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(4, 9, 0, 0) };
            dot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            var text = Paragraph(line, 0); Grid.SetColumn(text, 1);
            row.Children.Add(dot); row.Children.Add(text);
            page.Children.Add(row);
        }
    }

    private static void Step(Panel page, int number, string text, UIElement? picture = null)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 10) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(Badge(number));
        var body = new StackPanel(); Grid.SetColumn(body, 1);
        body.Children.Add(Paragraph(text, 0));
        if (picture is not null) { if (picture is FrameworkElement element) element.Margin = new Thickness(0, 10, 0, 0); body.Children.Add(picture); }
        row.Children.Add(body);
        page.Children.Add(row);
    }

    private static void Question(Panel page, string question, string answer)
    {
        var box = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8) };
        box.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        box.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = question, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3) });
        var reply = Paragraph(answer, 0); reply.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        stack.Children.Add(reply);
        box.Child = stack;
        page.Children.Add(box);
    }

    private enum NoteKind { Good, Tip, Warn }

    private static Border Note(string heading, string text, NoteKind kind)
    {
        var box = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 2, 0, 12) };
        box.SetResourceReference(Border.BackgroundProperty, kind switch { NoteKind.Good => "OkSoftBrush", NoteKind.Warn => "DangerSoftBrush", _ => "AccentTintBrush" });
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new Path
        {
            Data = (Geometry)Application.Current.FindResource(kind switch { NoteKind.Good => "IconCheck", NoteKind.Warn => "IconWarning", _ => "IconClock" }),
            StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform, Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 3, 0, 0)
        };
        string ink = kind switch { NoteKind.Good => "OkTextBrush", NoteKind.Warn => "DangerTextBrush", _ => "AccentInkBrush" };
        icon.SetResourceReference(Shape.StrokeProperty, ink);
        var stack = new StackPanel(); Grid.SetColumn(stack, 1);
        var title = new TextBlock { Text = heading, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(TextBlock.ForegroundProperty, ink);
        stack.Children.Add(title);
        if (!string.IsNullOrEmpty(text)) { var body = Paragraph(text, 0); body.Margin = new Thickness(0, 3, 0, 0); stack.Children.Add(body); }
        grid.Children.Add(icon); grid.Children.Add(stack);
        box.Child = grid;
        return box;
    }

    // —— Pictures: simplified drawings of what the user will see. They follow the theme and the interface language. ——

    private static Border Badge(int number)
    {
        var badge = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, -1, 0, 0) };
        badge.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        var digit = new TextBlock { Text = number.ToString(System.Globalization.CultureInfo.InvariantCulture), FontWeight = FontWeights.Bold, FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        digit.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
        badge.Child = digit;
        return badge;
    }

    private StackPanel Picture(UIElement drawing, string caption)
    {
        var frame = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 14, 16, 14), Child = drawing };
        frame.SetResourceReference(Border.BackgroundProperty, "WellBrush");
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        stack.Children.Add(frame);
        var label = new TextBlock { Text = caption, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 5, 0, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "FaintBrush");
        stack.Children.Add(label);
        return stack;
    }

    private static Path Glyph(Geometry data, string brush, double size = 16)
    {
        var path = new Path
        {
            Data = data, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center
        };
        path.SetResourceReference(Shape.StrokeProperty, brush);
        return path;
    }

    private static Border Surface(UIElement child, Thickness padding)
    {
        var surface = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = padding, Child = child, SnapsToDevicePixels = true };
        surface.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        surface.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        return surface;
    }

    private static Border MockButton(string text, bool highlighted)
    {
        var label = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        var button = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(highlighted ? 2 : 1), Padding = new Thickness(10, 4, 10, 4), Child = label, VerticalAlignment = VerticalAlignment.Center };
        button.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        button.SetResourceReference(Border.BorderBrushProperty, highlighted ? "AccentBrush" : "ControlBorderBrush");
        if (highlighted) label.FontWeight = FontWeights.SemiBold;
        return button;
    }

    // Recording-free diagram of the idea: the recording goes through engine + model and comes out as subtitles.
    private UIElement FlowPicture()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0) };
        UIElement Box(Geometry icon, string text, bool accent = false)
        {
            var stack = new StackPanel { Orientation = Orientation.Horizontal };
            stack.Children.Add(Glyph(icon, accent ? "AccentInkBrush" : "MutedBrush", 15));
            stack.Children.Add(new TextBlock { Text = text, FontSize = 12.5, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap });
            var box = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(11, 6, 12, 6), Child = stack, BorderThickness = new Thickness(1) };
            box.SetResourceReference(Border.BackgroundProperty, accent ? "AccentTintBrush" : "SurfaceBrush");
            box.SetResourceReference(Border.BorderBrushProperty, accent ? "AccentBrush" : "LineBrush");
            return box;
        }
        UIElement Arrow() => new TextBlock { Text = "→", FontSize = 15, Margin = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        UIElement Plus() => new TextBlock { Text = "+", FontSize = 15, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(Box(MicGeometry, T("录音", "錄音", "Recording")));
        row.Children.Add(Arrow());
        row.Children.Add(Box(GearGeometry, T("识别程序", "辨識程式", "Engine"), accent: true));
        row.Children.Add(Plus());
        row.Children.Add(Box(BookGeometry, T("模型文件", "模型檔案", "Model"), accent: true));
        row.Children.Add(Arrow());
        row.Children.Add(Box(BubbleGeometry, T("文字和字幕", "文字和字幕", "Text and subtitles")));
        return row;
    }

    // One settings row as it appears on the Recognize & import page.
    private static UIElement SettingsRowPicture(string label, string value, string button, bool highlightButton)
    {
        var row = new DockPanel { LastChildFill = true, MinHeight = 34 };
        var name = new TextBlock { Text = label, Width = 48, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(name, Dock.Left); row.Children.Add(name);
        var action = MockButton(button, highlightButton); action.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(action, Dock.Right); row.Children.Add(action);
        var path = new TextBlock { Text = value, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        path.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        row.Children.Add(path);
        return Surface(row, new Thickness(14, 6, 8, 6));
    }

    private enum Mark { Good, Bad, Faded }

    private static UIElement FileRow(Geometry icon, string name, string note, Mark mark)
    {
        var row = new DockPanel { LastChildFill = true, MinHeight = 32 };
        var tag = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        if (mark != Mark.Faded) tag.Children.Add(Glyph(mark == Mark.Good ? (Geometry)Application.Current.FindResource("IconCheck") : CrossGeometry,
            mark == Mark.Good ? "OkTextBrush" : "DangerTextBrush", 12));
        var noteText = new TextBlock { Text = note, FontSize = 12, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
        noteText.SetResourceReference(TextBlock.ForegroundProperty, mark switch { Mark.Good => "OkTextBrush", Mark.Bad => "DangerTextBrush", _ => "FaintBrush" });
        if (mark == Mark.Good) noteText.FontWeight = FontWeights.SemiBold;
        tag.Children.Add(noteText);
        DockPanel.SetDock(tag, Dock.Right); row.Children.Add(tag);
        var file = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        file.Children.Add(Glyph(icon, mark == Mark.Good ? "TextBrush" : "FaintBrush", 15));
        var title = new TextBlock { Text = name, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        if (mark == Mark.Good) title.FontWeight = FontWeights.SemiBold;
        else title.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        file.Children.Add(title);
        row.Children.Add(file);
        var line = new Border { Child = row, CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 2, 10, 2), BorderThickness = new Thickness(mark == Mark.Good ? 2 : 0), Margin = new Thickness(0, 2, 0, 2) };
        if (mark == Mark.Good)
        {
            line.SetResourceReference(Border.BackgroundProperty, "OkSoftBrush");
            line.SetResourceReference(Border.BorderBrushProperty, "OkBrush");
        }
        if (mark == Mark.Bad) row.Opacity = 0.75;
        return line;
    }

    // A file window opened at <path>, with its files.
    private static UIElement FilePickerPicture(string[] path, params (Geometry Icon, string Name, string Note, Mark Mark)[] files)
    {
        var stack = new StackPanel();
        var crumbs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 8) };
        crumbs.Children.Add(Glyph((Geometry)Application.Current.FindResource("IconFolder"), "MutedBrush", 14));
        for (int index = 0; index < path.Length; index++)
        {
            if (index > 0) crumbs.Children.Add(new TextBlock { Text = "›", Margin = new Thickness(7, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            var part = new TextBlock { Text = path[index], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(index == 0 ? 7 : 0, 0, 0, 0) };
            if (index == path.Length - 1) part.FontWeight = FontWeights.SemiBold;
            crumbs.Children.Add(part);
        }
        stack.Children.Add(crumbs);
        foreach (var file in files) stack.Children.Add(FileRow(file.Icon, file.Name, file.Note, file.Mark));
        return Surface(stack, new Thickness(10, 10, 10, 8));
    }

    // A web page's file list under <heading>, each file with a download arrow.
    private static UIElement DownloadListPicture(string heading, params (Geometry Icon, string Name, string Note, Mark Mark)[] files)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = heading, FontWeight = FontWeights.SemiBold, FontSize = 13.5, Margin = new Thickness(2, 0, 0, 8) });
        foreach (var file in files)
        {
            var line = new DockPanel { LastChildFill = true };
            var arrow = Glyph(DownloadGeometry, file.Mark == Mark.Good ? "OkTextBrush" : "FaintBrush", 14);
            arrow.Margin = new Thickness(8, 0, 2, 0);
            DockPanel.SetDock(arrow, Dock.Right); line.Children.Add(arrow);
            line.Children.Add(FileRow(file.Icon, file.Name, file.Note, file.Mark));
            stack.Children.Add(line);
        }
        return Surface(stack, new Thickness(10, 10, 10, 8));
    }

    // The right-click menu of a file, with the item to choose lit.
    private static UIElement ContextMenuPicture(string fileName, string first, string chosen, string last)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var file = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(4, 6, 18, 0), Width = 132 };
        var zip = Glyph(ZipGeometry, "MutedBrush", 34); zip.HorizontalAlignment = HorizontalAlignment.Center;
        file.Children.Add(zip);
        file.Children.Add(new TextBlock { Text = fileName, FontSize = 12, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap });
        row.Children.Add(file);
        var menu = new StackPanel { Width = 190 };
        foreach (string item in new[] { first, chosen, last })
        {
            var text = new TextBlock { Text = item, VerticalAlignment = VerticalAlignment.Center };
            var line = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6), Child = text, BorderThickness = new Thickness(item == chosen ? 2 : 0), Margin = new Thickness(0, 1, 0, 1) };
            if (item == chosen)
            {
                text.FontWeight = FontWeights.SemiBold;
                line.SetResourceReference(Border.BackgroundProperty, "AccentTintBrush");
                line.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            }
            menu.Children.Add(line);
        }
        row.Children.Add(Surface(menu, new Thickness(4)));
        return row;
    }

    // The hardware choice drawn as the pop-up's three entries, with the recommended one marked.
    private UIElement SegmentedPicture(int recommended, params string[] choices)
    {
        var stack = new StackPanel();
        for (int index = 0; index < choices.Length; index++)
        {
            bool chosen = index + 1 == recommended;
            var line = new DockPanel { LastChildFill = true };
            if (chosen)
            {
                var hint = new TextBlock { Text = T("不确定就选这个", "不確定就選這個", "Choose this when unsure"), FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "OkTextBrush");
                DockPanel.SetDock(hint, Dock.Right); line.Children.Add(hint);
            }
            var text = new TextBlock { Text = choices[index], VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
            if (chosen) text.FontWeight = FontWeights.SemiBold;
            line.Children.Add(text);
            var row = new Border { Child = line, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6), BorderThickness = new Thickness(chosen ? 2 : 0), Margin = new Thickness(0, 1, 0, 1) };
            if (chosen)
            {
                row.SetResourceReference(Border.BackgroundProperty, "OkSoftBrush");
                row.SetResourceReference(Border.BorderBrushProperty, "OkBrush");
            }
            stack.Children.Add(row);
        }
        return Surface(stack, new Thickness(4));
    }

    // Four common multilingual models with approximate size and when to use them.
    private UIElement ModelTablePicture()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.55, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.9, GridUnitType.Star) });
        string[][] rows =
        [
            [T("模型文件", "模型檔案", "Model file"), T("大约大小", "大約大小", "About"), T("适合", "適合", "Good for")],
            ["ggml-base.bin", "150 MB", bundled ? T("先用它，速度快（完整版已自带）", "先用它，速度快（完整版已內建）", "Start here; fast (included in the complete package)") : T("先用它，速度快", "先用它，速度快", "Start here; fast")],
            ["ggml-small.bin", "490 MB", T("更准一些，普通电脑也能用", "更準一些，一般電腦也能用", "More accurate; fine on most computers")],
            ["ggml-large-v3-turbo.bin", "1.6 GB", T("准确度高，适合较新的电脑或有独立显卡", "準確度高，適合較新的電腦或有獨立顯示卡", "High accuracy; for newer computers or a graphics card")],
            ["ggml-large-v3.bin", "3.1 GB", T("最大最慢，一般用 turbo 就够", "最大最慢，一般用 turbo 就夠", "Largest and slowest; turbo is usually enough")]
        ];
        for (int r = 0; r < rows.Length; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (r > 0)
            {
                var rule = new Border { BorderThickness = new Thickness(0, 1, 0, 0) };
                rule.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                Grid.SetRow(rule, r); Grid.SetColumnSpan(rule, 3); grid.Children.Add(rule);
            }
            for (int c = 0; c < 3; c++)
            {
                var cell = new TextBlock { Text = rows[r][c], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(c == 0 ? 2 : 10, 7, 4, 7), VerticalAlignment = VerticalAlignment.Center, FontSize = r == 0 ? 12 : 12.5 };
                if (r == 0) { cell.FontWeight = FontWeights.SemiBold; cell.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); }
                else if (c == 0) cell.FontWeight = FontWeights.SemiBold;
                Grid.SetRow(cell, r); Grid.SetColumn(cell, c); grid.Children.Add(cell);
            }
        }
        return Surface(grid, new Thickness(12, 4, 12, 4));
    }

    private void Link(Panel page, string label, OfficialPage destination)
    {
        // Destination is a closed enum, not a user-entered URL or filesystem path. The click
        // captures this constant; changing a control's Tag cannot alter where it navigates.
        string url = destination switch
        {
            OfficialPage.Releases => ReleasesUrl, OfficialPage.Models => ModelsUrl,
            _ => throw new ArgumentOutOfRangeException(nameof(destination))
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(Glyph((Geometry)Application.Current.FindResource("IconExport"), "PrimaryTextBrush", 13));
        content.Children.Add(new TextBlock { Text = label, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Content = content, Tag = url, ToolTip = url, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(34, 0, 0, 14),
            Style = (Style)Application.Current.FindResource("PrimaryButton"), MinHeight = 32, Padding = new Thickness(14, 0, 16, 0)
        };
        Ui.SetRadius(button, new CornerRadius(8));
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) =>
        {
            try
            {
                OpenLink(url);
                linkStatus.Text = T("已在浏览器打开官方页面，请在浏览器里下载。", "已在瀏覽器開啟官方頁面，請在瀏覽器裡下載。",
                    "The official page opened in your browser. Download the file there.");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
            {
                linkStatus.Text = T("无法打开浏览器：", "無法開啟瀏覽器：", "Could not open the browser: ") + ex.Message;
            }
        };
        page.Children.Add(button);
    }

    private string T(string simplified, string traditional, string english) => language switch
    { "en" => english, "zh-Hant" => traditional, _ => simplified };

    private enum OfficialPage { Releases, Models }
}
