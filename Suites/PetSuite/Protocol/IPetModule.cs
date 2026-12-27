namespace Elvi.PetSuite.Protocol;

public interface IPetModule
{
    string? CssCode => null;
    string? HtmlCode => null;
    string? JsCode => null;

    void OnStart() { }
}
