namespace Wnginx;

internal static class ProductInfo
{
    public static readonly string Label = $"Wnginx v{typeof(ProductInfo).Assembly.GetName().Version!.ToString(3)} · ©Lovespite";
    public const string SupportEmail = "ruan_xudong@wuxiapptec.com";
}
