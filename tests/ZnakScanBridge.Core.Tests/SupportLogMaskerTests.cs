using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class SupportLogMaskerTests
{
    [Fact]
    public void Mask_ReplacesPhonesUserProfileFoldersIpsAndFileNames()
    {
        var config = new AppConfig
        {
            InDir = @"C:\Users\Sensor\Documents\ZnakScan\In",
            OutDir = @"C:\Users\Sensor\Documents\ZnakScan\Out",
            ProcessedDir = @"C:\Users\Sensor\Documents\ZnakScan\Processed",
        };
        config.PairedDevices.Add(new PairedDevice { Name = "Приёмка Иван", Ip = "192.168.1.20" });
        config.RelaySessions.Add(new RelaySession { Name = "Pixel 7" });

        var masker = new SupportLogMasker(
            config, userName: "Sensor", userProfile: @"C:\Users\Sensor");

        var text =
            "user=Sensor profile=C:\\Users\\Sensor\\Documents " +
            "in=C:\\Users\\Sensor\\Documents\\ZnakScan\\In\\task_20260101_001.csv " +
            "out=C:\\Users\\Sensor\\Documents\\ZnakScan\\Out\\result_task_20260101.json " +
            "processed=C:\\Users\\Sensor\\Documents\\ZnakScan\\Processed " +
            "phones: «Приёмка Иван», «Pixel 7»; " +
            "lan=192.168.1.20 ipv6=fe80::1 ipv6b=2001:db8::2; " +
            "files: task001.csv result.csv result_20260101.json; " +
            "версия 1.3.38, HTTP 400, sid=0123456789abcdef0123456789abcdef";

        var masked = masker.Mask(text);

        Assert.Contains(SupportLogMasker.UserPlaceholder, masked);
        Assert.Contains(SupportLogMasker.ProfilePlaceholder, masked);
        Assert.Contains("<папка In>", masked);
        Assert.Contains("<папка Out>", masked);
        Assert.Contains("<папка Processed>", masked);
        Assert.Contains(SupportLogMasker.PhonePlaceholder, masked);
        Assert.Contains(SupportLogMasker.IpPlaceholder, masked);
        Assert.Contains(SupportLogMasker.FilePlaceholder, masked);

        Assert.DoesNotContain("Приёмка Иван", masked);
        Assert.DoesNotContain("Pixel 7", masked);
        Assert.DoesNotContain("Sensor", masked);
        Assert.DoesNotContain("192.168.1.20", masked);
        Assert.DoesNotContain("fe80::1", masked);
        Assert.DoesNotContain("2001:db8::2", masked);
        Assert.DoesNotContain("task001.csv", masked);
        Assert.DoesNotContain("result_20260101.json", masked);

        // Versions, status codes and technical identifiers stay readable.
        Assert.Contains("1.3.38", masked);
        Assert.Contains("HTTP 400", masked);
        Assert.Contains("0123456789abcdef0123456789abcdef", masked);
    }

    [Fact]
    public void Mask_HandlesEmptyConfigAndNullText()
    {
        var masker = new SupportLogMasker(new AppConfig(), "U", @"C:\Users\U");

        Assert.Equal("", masker.Mask(null));
        Assert.Equal("ok", masker.Mask("ok"));
    }
}
