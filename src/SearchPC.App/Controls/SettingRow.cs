using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using FluentIcons.Common;

namespace SearchPC.App.Controls;

/// <summary>Linha de configuração no estilo do app Configurações do Windows 11: ícone, título, descrição e um controle à direita.</summary>
public class SettingRow : ContentControl
{
    public static readonly StyledProperty<Symbol> IconProperty = AvaloniaProperty.Register<SettingRow, Symbol>(nameof(Icon), Symbol.Settings);
    public static readonly StyledProperty<string> TitleProperty = AvaloniaProperty.Register<SettingRow, string>(nameof(Title), "");
    public static readonly StyledProperty<string?> DescriptionProperty = AvaloniaProperty.Register<SettingRow, string?>(nameof(Description));

    public Symbol Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Description { get => GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
}

public static class Converters
{
    /// <summary>Nome do ícone (string em Tag) → Symbol.</summary>
    public static readonly IValueConverter ToSymbol = new FuncValueConverter<object?, Symbol>(v =>
        v is Symbol s ? s : Enum.TryParse<Symbol>(v?.ToString(), out var r) ? r : Symbol.Circle);
}

/// <summary>enum ⇄ string (para ComboBox com SelectedValue + SelectedValueBinding em Tag).</summary>
public sealed class EnumStringConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value?.ToString();

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string s && targetType.IsEnum && Enum.TryParse(targetType, s, out var r)) return r;
        return Avalonia.Data.BindingOperations.DoNothing;
    }
}

public static class ResourceExtensions
{
    /// <summary>Liga a propriedade a um recurso do tema (acompanha a troca claro/escuro).</summary>
    public static T BindResource<T>(this T control, Avalonia.AvaloniaProperty property, string key) where T : Avalonia.Controls.Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }
}
