using Application.Common.Data;
using Application.Common.Exceptions;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.IdentityModel.Tokens;
using System.Text;

namespace Application.Common.Mapping
{
    public class ExceptionMapper : IExceptionMapper
    {
        private readonly Dictionary<Type, ExceptionMapResult> _map;

        public ExceptionMapper()
        {
            _map = new()
        {
            { typeof(UnauthorizedAccessException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Unauthorized,
                Title = "Unauthorized",
                ErrorCode = "unauthorized"
            }},

            { typeof(ForbiddenException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Forbidden,
                Title = "Forbidden",
                ErrorCode = "forbidden"
            }},

            { typeof(KeyNotFoundException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.NotFound,
                Title = "Not Found",
                ErrorCode = "not_found"
            }},

            { typeof(ConflictException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Conflict,
                Title = "Conflict",
                ErrorCode = "conflict"
            }},

            { typeof(LockedOutException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Locked,
                Title = "Account Locked",
                ErrorCode = "account_locked"
            }},

            { typeof(DbUpdateException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Conflict,
                Title = "Database Error",
                ErrorCode = "db_update_error"
            }},

            { typeof(DbUpdateConcurrencyException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Conflict,
                Title = "Concurrency Conflict",
                ErrorCode = "concurrency_conflict"
            }},

            { typeof(SecurityTokenExpiredException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Unauthorized,
                Title = "Token Expired",
                ErrorCode = "token_expired"
            }},

            { typeof(SecurityTokenInvalidSignatureException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Unauthorized,
                Title = "Invalid Token Signature",
                ErrorCode = "invalid_token_signature"
            }},

            { typeof(SecurityTokenException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Forbidden,
                Title = "Token Error",
                ErrorCode = "token_error"
            }},

            { typeof(FluentValidation.ValidationException), new ExceptionMapResult{

                StatusCode = (int)HttpStatusCode.BadRequest,
                Title = "Validation Failed",
                ErrorCode = "validation_failed"
            }},


            { typeof(ArgumentException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.BadRequest,
                Title = "Bad Request",
                ErrorCode = "bad_request"
            }},

            { typeof(InvalidOperationException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.BadRequest,
                Title = "Invalid Operation",
                ErrorCode = "invalid_operation"
            }},

            { typeof(NoCompanyException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.NotFound,
                Title = "No Company",
                ErrorCode = "no_company"
            }},

            { typeof(EmailDeliveryException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.ServiceUnavailable,
                Title = "Email Delivery Failed",
                ErrorCode = "email_delivery_failed"
            }},

            { typeof(QueryCapacityExceededException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.ServiceUnavailable,
                Title = "Query Capacity Exceeded",
                ErrorCode = "query_capacity_exceeded"
            }},

            { typeof(SubscriptionRequiredException), new ExceptionMapResult {
                StatusCode = (int)HttpStatusCode.Forbidden,
                Title = "Subscription Required",
                ErrorCode = "subscription_required"
            }},
        };
        }

        public ExceptionMapResult Map(Exception ex)
        {
            var type = ex.GetType();

            // Only a unique violation is a client conflict. Any other failed
            // database update is a server error, not a 409.
            if (type == typeof(DbUpdateException) &&
                ex is DbUpdateException dbUpdate &&
                !dbUpdate.IsUniqueViolation())
            {
                return new ExceptionMapResult
                {
                    StatusCode = (int)HttpStatusCode.InternalServerError,
                    Title = "Internal Server Error",
                    ErrorCode = "server_error"
                };
            }

            if (!_map.TryGetValue(type, out var result))
                return new ExceptionMapResult
                {
                    StatusCode = (int)HttpStatusCode.InternalServerError,
                    Title = "Internal Server Error",
                    ErrorCode = "server_error"
                };

            // Exceptions that carry their own code (e.g. ConflictException
            // subcodes, EmailDeliveryException configuration errors) expose a
            // more specific code than the type default. Clone so the shared
            // dictionary entry is never mutated.
            var specificCode = ex switch
            {
                ConflictException conflict => conflict.Code,
                EmailDeliveryException email => email.Code,
                _ => null
            };

            if (specificCode is null)
                return result;

            return new ExceptionMapResult
            {
                StatusCode = result.StatusCode,
                Title = result.Title,
                ErrorCode = specificCode
            };
        }
    }
}
