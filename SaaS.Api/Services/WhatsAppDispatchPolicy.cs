namespace SaaS.Api.Services;

// Administrative rollout gates, independent of the individual template approval.
public static class WhatsAppDispatchPolicy
{
    public static bool Enabled(IConfiguration config) =>
        config.GetValue<bool>("WhatsApp:Enabled") && config.GetValue<bool>("WhatsApp:CommercialSendingEnabled");

    public static bool TestMode(IConfiguration config) => config.GetValue<bool>("WhatsApp:TestMode:Enabled");

    public static bool OwnerAllowed(IConfiguration config,int owner)
    {
        if(!Enabled(config)||owner<=0)return false;
        var allowed=config.GetValue<int>("WhatsApp:DispatchAllowedUserId");
        if(TestMode(config))
            return allowed==owner && config.GetValue<int>("WhatsApp:TestMode:AllowedUserId")==owner;
        return allowed>0 ? allowed==owner : allowed==0 && config.GetValue<bool>("WhatsApp:DispatchAllTenants");
    }

    public static bool RecipientAllowed(IConfiguration config,int owner,string waba,string phone,string recipient)
    {
        if(!OwnerAllowed(config,owner)||!WhatsAppSignupAssets.IdValido(waba)||!WhatsAppSignupAssets.IdValido(phone)
            ||WhatsAppTemplateDispatch.NormalizePhone(recipient)!=recipient)return false;
        if(!TestMode(config))return true;
        return recipient==WhatsAppTemplateDispatch.NormalizePhone(config["WhatsApp:TestMode:Recipient"])
            && phone==config["WhatsApp:TestMode:PhoneNumberId"] && waba==config["WhatsApp:TestMode:WabaId"];
    }

    // This indicates configured commercial dispatch, not guaranteed delivery or template approval.
    public static bool CommercialAvailable(IConfiguration config,int owner) =>
        OwnerAllowed(config,owner) && !TestMode(config)
        && config.GetValue<decimal>("WhatsApp:UtilityCostCeilingBrl")>0
        && config.GetValue<decimal>("WhatsApp:MarketingCostCeilingBrl")>0;
}
