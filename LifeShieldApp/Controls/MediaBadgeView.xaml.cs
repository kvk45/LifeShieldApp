namespace LifeShieldApp.Controls;

public partial class MediaBadgeView : ContentView
{
    public static readonly BindableProperty BadgeTextProperty =
        BindableProperty.Create(nameof(BadgeText), typeof(string), typeof(MediaBadgeView), string.Empty);

    public static readonly BindableProperty BadgeBackgroundColorProperty =
        BindableProperty.Create(nameof(BadgeBackgroundColor), typeof(Color), typeof(MediaBadgeView), Color.FromArgb("#1A1A24"));

    public static readonly BindableProperty BadgeTextColorProperty =
        BindableProperty.Create(nameof(BadgeTextColor), typeof(Color), typeof(MediaBadgeView), Color.FromArgb("#00E5FF"));

    public string BadgeText
    {
        get => (string)GetValue(BadgeTextProperty);
        set => SetValue(BadgeTextProperty, value);
    }

    public Color BadgeBackgroundColor
    {
        get => (Color)GetValue(BadgeBackgroundColorProperty);
        set => SetValue(BadgeBackgroundColorProperty, value);
    }

    public Color BadgeTextColor
    {
        get => (Color)GetValue(BadgeTextColorProperty);
        set => SetValue(BadgeTextColorProperty, value);
    }

    public MediaBadgeView()
    {
        InitializeComponent();
    }
}
