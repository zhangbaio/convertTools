namespace PlatformPublisher.Kuaishou.Publishing;

public enum KuaishouOperatorPortal
{
    Legacy,
    Native,
}

public enum KuaishouOperatorLoginStatus
{
    ScanRequired,
    AccountMismatch,
    AccountUnverified,
    Saved,
    NewerStateKept,
    OtherPortalOpened,
    LoggedOut,
    LogoutNewerStateKept,
    RetryingVerification,
    StateMissing,
    StateUnreadable,
    Verifying,
    Cancelled,
    SavedElsewhere,
    Browsing,
}
