namespace LeadStoreAutoBot.Services;

/// <summary>The request may have reached CRM. Never retry it blindly.</summary>
public sealed class UnconfirmedSaveException(string message) : Exception(message);
