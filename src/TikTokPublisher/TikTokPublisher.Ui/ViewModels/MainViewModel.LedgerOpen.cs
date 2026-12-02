using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class MainViewModel
{
    public void FillLedgerLoginPassword(AccountItemViewModel account, TikTokLedgerOpenAccount source) =>
        _store.FillLedgerLoginPassword(account.Model, source);

    public IReadOnlyList<AccountItemViewModel> FindLedgerAccounts(string email)
    {
        var ids = _store.FindLedgerAccounts(email).Select(account => account.Id).ToHashSet(StringComparer.Ordinal);
        return Accounts.Where(account => ids.Contains(account.Id)).ToArray();
    }

    public AccountItemViewModel ImportLedgerAccount(TikTokLedgerOpenAccount source)
    {
        var account = new AccountItemViewModel(_store.ImportLedgerAccount(source));
        Accounts.Add(account);
        RefreshFilteredAccounts();
        _xingeRemoteCommandService.RequestAccountRosterSync();
        return account;
    }
}
