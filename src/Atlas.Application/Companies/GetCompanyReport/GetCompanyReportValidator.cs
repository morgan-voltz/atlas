using FluentValidation;

namespace Atlas.Application.Companies.GetCompanyReport;

internal sealed class GetCompanyReportValidator : AbstractValidator<GetCompanyReportQuery>
{
    public GetCompanyReportValidator()
    {
        RuleFor(query => query.UserId).NotEmpty();
        RuleFor(query => query.Siren).NotEmpty();
    }
}
