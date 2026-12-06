using Atlas.Application.Notifications;
using Atlas.Application.Notifications.GetMyDevices;
using Atlas.Application.Notifications.RegisterDevice;
using Atlas.Application.Notifications.UnregisterDevice;
using Atlas.Application.UnitTests.Common;
using Atlas.Domain.Common;
using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Notifications;

public class DeviceHandlersTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 28, 10, 0, 0, TimeSpan.Zero);

    private readonly IDeviceRegistrationRepository _devices = Substitute.For<IDeviceRegistrationRepository>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    public DeviceHandlersTests()
    {
        _clock.UtcNow.Returns(Now);
    }

    [Fact]
    public async Task Register_fails_when_token_is_empty()
    {
        var handler = new RegisterDeviceHandler(_devices, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RegisterDeviceCommand(Guid.NewGuid(), "FcmAndroid", "", null),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("devices.invalid_token");
    }

    [Fact]
    public async Task Register_fails_when_platform_is_unknown()
    {
        var handler = new RegisterDeviceHandler(_devices, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RegisterDeviceCommand(Guid.NewGuid(), "BlackBerry", "token-abc", null),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("devices.invalid_platform");
    }

    [Fact]
    public async Task Register_persists_new_device()
    {
        Guid userId = Guid.NewGuid();
        var handler = new RegisterDeviceHandler(_devices, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RegisterDeviceCommand(userId, "FcmAndroid", "fcm-token-abc", "Pixel 8"),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _devices.DidNotReceive().DeleteByTokenOfOtherUsersAsync(
            Arg.Any<string>(), Arg.Any<UserId>(), Arg.Any<CancellationToken>());
        await _devices.Received(1).AddAsync(
            Arg.Is<DeviceRegistration>(d =>
                d.UserId == new UserId(userId)
                && d.Platform == DevicePlatform.FcmAndroid
                && d.Token == "fcm-token-abc"
                && d.Label == "Pixel 8"),
            Arg.Any<CancellationToken>());
        await _unitOfWork.ShouldHaveSavedOnceExpectingAsync(UniqueConstraint.DeviceRegistrationToken);
    }

    [Fact]
    public async Task Register_touches_existing_device_when_token_already_known()
    {
        Guid userId = Guid.NewGuid();
        var existing = DeviceRegistration.Register(new UserId(userId), DevicePlatform.FcmAndroid, "fcm-token-abc", "Pixel", Now.AddDays(-1));
        _devices.GetByTokenAsync("fcm-token-abc", Arg.Any<CancellationToken>()).Returns(existing);

        var handler = new RegisterDeviceHandler(_devices, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RegisterDeviceCommand(userId, "FcmAndroid", "fcm-token-abc", null),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(existing.Id.Value);
        await _devices.DidNotReceive().AddAsync(Arg.Any<DeviceRegistration>(), Arg.Any<CancellationToken>());
        await _devices.DidNotReceive().RemoveAsync(Arg.Any<DeviceRegistration>(), Arg.Any<CancellationToken>());
        await _devices.DidNotReceive().DeleteByTokenOfOtherUsersAsync(
            Arg.Any<string>(), Arg.Any<UserId>(), Arg.Any<CancellationToken>());
        existing.LastSeenAt.Should().Be(Now);
        await _unitOfWork.ShouldHaveSavedOnceExpectingAsync(UniqueConstraint.DeviceRegistrationToken);
    }

    [Fact]
    public async Task Register_transfers_a_token_still_registered_by_another_user_to_the_current_user()
    {
        // Un autre compte s'est connecté sur l'appareil : le token (unique globalement) lui appartient désormais.
        // Avant correctif : insertion d'un doublon → violation de l'index unique sur le token → 500.
        Guid previousOwnerId = Guid.NewGuid();
        Guid currentUserId = Guid.NewGuid();
        var previous = DeviceRegistration.Register(
            new UserId(previousOwnerId), DevicePlatform.ApnsIos, "shared-token", "iPhone d'Alice", Now.AddDays(-30));
        _devices.GetByTokenAsync("shared-token", Arg.Any<CancellationToken>()).Returns(previous);

        var handler = new RegisterDeviceHandler(_devices, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RegisterDeviceCommand(currentUserId, "FcmAndroid", " shared-token ", "Pixel de Bob"),
            CancellationToken.None);

        // L'ancien enregistrement est retiré (l'appareil ne reçoit plus les notifications de l'ancien compte), par une
        // suppression ensembliste sur le token normalisé : pas par l'entité lue, qui a pu disparaître entre-temps…
        result.IsSuccess.Should().BeTrue();
        await _devices.Received(1).DeleteByTokenOfOtherUsersAsync(
            "shared-token", new UserId(currentUserId), Arg.Any<CancellationToken>());
        await _devices.DidNotReceive().RemoveAsync(Arg.Any<DeviceRegistration>(), Arg.Any<CancellationToken>());

        // … et un enregistrement neuf est créé pour le compte courant, sans rien reprendre de l'ancien.
        result.Value.Should().NotBe(previous.Id.Value);
        await _devices.Received(1).AddAsync(
            Arg.Is<DeviceRegistration>(d =>
                d.Id.Value == result.Value
                && d.UserId == new UserId(currentUserId)
                && d.Token == "shared-token"
                && d.Platform == DevicePlatform.FcmAndroid
                && d.Label == "Pixel de Bob"
                && d.RegisteredAt == Now
                && d.LastSeenAt == Now),
            Arg.Any<CancellationToken>());
        await _unitOfWork.ShouldHaveSavedOnceExpectingAsync(UniqueConstraint.DeviceRegistrationToken);
        previous.LastSeenAt.Should().Be(Now.AddDays(-30), "l'enregistrement de l'ancien compte n'est pas « touché »");
    }

    [Fact]
    public async Task Register_touches_the_registration_stored_by_a_concurrent_request_of_the_same_user()
    {
        // Même token envoyé deux fois en parallèle : l'autre requête l'a enregistré entre notre lecture et notre
        // enregistrement (docs/17 §16). Rejouée sur l'état relu, celle-ci n'en est qu'un « touch » : même identifiant.
        Guid userId = Guid.NewGuid();
        var concurrent = DeviceRegistration.Register(
            new UserId(userId), DevicePlatform.FcmAndroid, "fcm-token-abc", "Pixel", Now.AddSeconds(-1));
        _devices.GetByTokenAsync("fcm-token-abc", Arg.Any<CancellationToken>())
            .Returns((DeviceRegistration?)null, concurrent);
        _unitOfWork.LosesNextInsertRaceOn(UniqueConstraint.DeviceRegistrationToken);

        Result<Guid> result = await new RegisterDeviceHandler(_devices, _clock, _unitOfWork).Handle(
            new RegisterDeviceCommand(userId, "FcmAndroid", "fcm-token-abc", "Pixel"),
            CancellationToken.None);

        result.Value.Should().Be(concurrent.Id.Value);
        concurrent.LastSeenAt.Should().Be(Now);
        await _devices.Received(1).AddAsync(Arg.Any<DeviceRegistration>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Register_transfers_the_token_registered_at_the_same_instant_by_another_account()
    {
        // Deux comptes sur le même appareil au même instant : l'autre a gagné la course d'insertion ; rejouée,
        // celle-ci transfère le token au compte courant comme un transfert ordinaire.
        Guid currentUserId = Guid.NewGuid();
        var concurrent = DeviceRegistration.Register(
            new UserId(Guid.NewGuid()), DevicePlatform.FcmAndroid, "shared-token", null, Now.AddSeconds(-1));
        _devices.GetByTokenAsync("shared-token", Arg.Any<CancellationToken>())
            .Returns((DeviceRegistration?)null, concurrent);
        _unitOfWork.LosesNextInsertRaceOn(UniqueConstraint.DeviceRegistrationToken);

        Result<Guid> result = await new RegisterDeviceHandler(_devices, _clock, _unitOfWork).Handle(
            new RegisterDeviceCommand(currentUserId, "FcmAndroid", "shared-token", null),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBe(concurrent.Id.Value);
        await _devices.Received(1).DeleteByTokenOfOtherUsersAsync(
            "shared-token", new UserId(currentUserId), Arg.Any<CancellationToken>());
        await _devices.Received(2).AddAsync(
            Arg.Is<DeviceRegistration>(d => d.UserId == new UserId(currentUserId)), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Register_after_a_transfer_does_not_reuse_the_label_of_the_previous_owner()
    {
        // Sans étiquette fournie, le nouvel enregistrement n'hérite pas de celle de l'ancien compte (fuite).
        var previous = DeviceRegistration.Register(
            new UserId(Guid.NewGuid()), DevicePlatform.FcmAndroid, "shared-token", "Pixel d'Alice", Now.AddDays(-3));
        _devices.GetByTokenAsync("shared-token", Arg.Any<CancellationToken>()).Returns(previous);

        Result<Guid> result = await new RegisterDeviceHandler(_devices, _clock, _unitOfWork).Handle(
            new RegisterDeviceCommand(Guid.NewGuid(), "FcmAndroid", "shared-token", null),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _devices.Received(1).AddAsync(
            Arg.Is<DeviceRegistration>(d => d.Label == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unregister_returns_not_found_when_device_belongs_to_other_user()
    {
        Guid attackerId = Guid.NewGuid();
        Guid ownerId = Guid.NewGuid();
        var device = DeviceRegistration.Register(new UserId(ownerId), DevicePlatform.ApnsIos, "apns-token", null, Now);
        _devices.GetByIdAsync(device.Id, Arg.Any<CancellationToken>()).Returns(device);

        var handler = new UnregisterDeviceHandler(_devices, _unitOfWork);

        Result result = await handler.Handle(
            new UnregisterDeviceCommand(attackerId, device.Id.Value),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("devices.not_found");
        await _devices.DidNotReceive().RemoveAsync(Arg.Any<DeviceRegistration>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unregister_removes_user_device()
    {
        Guid userId = Guid.NewGuid();
        var device = DeviceRegistration.Register(new UserId(userId), DevicePlatform.WindowsWns, "wns-token", "PC bureau", Now);
        _devices.GetByIdAsync(device.Id, Arg.Any<CancellationToken>()).Returns(device);

        var handler = new UnregisterDeviceHandler(_devices, _unitOfWork);

        Result result = await handler.Handle(
            new UnregisterDeviceCommand(userId, device.Id.Value),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _devices.Received(1).RemoveAsync(device, Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetMyDevices_returns_user_devices_ordered_by_last_seen_desc()
    {
        Guid userId = Guid.NewGuid();
        _devices.GetByUserAsync(new UserId(userId), Arg.Any<CancellationToken>())
            .Returns(new List<DeviceRegistration>
            {
                DeviceRegistration.Register(new UserId(userId), DevicePlatform.FcmAndroid, "tok1", "Pixel", Now.AddDays(-2)),
                DeviceRegistration.Register(new UserId(userId), DevicePlatform.ApnsIos, "tok2", "iPhone", Now),
            });

        Result<IReadOnlyList<DeviceRegistrationDto>> result = await new GetMyDevicesHandler(_devices)
            .Handle(new GetMyDevicesQuery(userId), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Should().HaveCount(2);
        result.Value![0].Label.Should().Be("iPhone");
        result.Value![1].Label.Should().Be("Pixel");
        // Le token ne doit jamais être renvoyé.
        typeof(DeviceRegistrationDto).GetProperty("Token").Should().BeNull();
    }
}
