using Microsoft.Extensions.Configuration;
using Moq;
using RedNb.Nacos.AspNetCore.Configuration;
using RedNb.Nacos.Config;
using Xunit;

namespace RedNb.Nacos.Http.Tests.Regression;

public sealed class ConfigurationProviderRecoveryTests
{
    [Fact]
    public void OptionalConfigurationKeepsListenerIntentAndExposesOutageDiagnostics()
    {
        var source = new NacosConfigurationSource { ReloadOnChange = true };
        source.Options.ServerAddresses = "127.0.0.1:1";
        source.ConfigItems.Add(new() { DataId = "created-later", Optional = true });

        var fake = new Mock<IConfigService>(MockBehavior.Strict);
        IConfigChangeListener? listener = null;
        fake.Setup(service => service.GetServerStatus()).Returns("DOWN");
        fake.Setup(service => service.AddListenerAsync(
                "created-later", "DEFAULT_GROUP", It.IsAny<IConfigChangeListener>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IConfigChangeListener, CancellationToken>((_, _, value, _) => listener = value)
            .Returns(Task.CompletedTask);
        fake.Setup(service => service.GetConfigAsync(
                "created-later", "DEFAULT_GROUP", It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("simulated outage"));
        fake.Setup(service => service.RemoveListener(
            "created-later", "DEFAULT_GROUP", It.IsAny<IConfigChangeListener>()));
        fake.Setup(service => service.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var provider = new NacosConfigurationProvider(source, fake.Object);
        using var root = new ConfigurationRoot([provider]);

        var outageStatus = Assert.Single(root.GetNacosConfigurationStatuses());
        Assert.Equal("DOWN", outageStatus.ServerStatus);
        Assert.True(outageStatus.IsLoaded);
        Assert.Equal(nameof(IOException), outageStatus.LastErrorType);
        Assert.NotNull(listener);
        Assert.Null(root["Created"]);

        listener!.OnReceiveConfigInfo(new ConfigInfo { Content = "{\"Created\":true}" });

        Assert.Equal("True", root["Created"], ignoreCase: true);
        var recoveredStatus = Assert.Single(root.GetNacosConfigurationStatuses());
        Assert.NotNull(recoveredStatus.LastSuccessfulReloadUtc);
        Assert.Null(recoveredStatus.LastErrorType);
    }
}
