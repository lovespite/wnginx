namespace Wnginx;

internal static class ProductInfo
{
    public static readonly string BackendVersion = typeof(ProductInfo).Assembly.GetName().Version!.ToString(3);
    public static readonly string Label = $"Wnginx v{BackendVersion} · ©Lovespite";
    public const string SupportEmail = "ruan_xudong@wuxiapptec.com";
}
