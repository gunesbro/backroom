namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>What <see cref="IMessageStore.AddPinAsync"/> did.</summary>
internal enum PinAdd
{
    Added = 0,
    Exists = 1,
    LimitReached = 2,
}
