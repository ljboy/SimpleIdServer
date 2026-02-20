// Copyright (c) SimpleIdServer. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.
using Microsoft.Extensions.Options;
using SimpleIdServer.IdServer.Domains;
using SimpleIdServer.IdServer.Options;
using SimpleIdServer.IdServer.Stores;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace SimpleIdServer.IdServer.Helpers
{
    public interface IAuthenticationHelper
    {
        string GetLogin(User user);
        Task<User> GetUserByLogin(string login, string realm, CancellationToken cancellationToken = default);
        Task<bool> AtLeastOneUserWithSameEmail(string login, string email, string realm, CancellationToken cancellationToken = default);
        Task<bool> AtLeastOneUserWithSameClaim(string login, string name, string value, string realm, CancellationToken cancellationToken = default);
    }

    public class AuthenticationHelper : IAuthenticationHelper
    {
        private readonly IdServerHostOptions _options;
        private readonly IUserRepository _userRepository;
        private readonly ILogger<AuthenticationHelper> _logger;

        public AuthenticationHelper(IOptions<IdServerHostOptions> options, IUserRepository userRepository, ILogger<AuthenticationHelper> logger)
        {
            _options = options.Value;
            _userRepository = userRepository;
            _logger = logger;
        }

        public string GetLogin(User user) => _options.IsEmailUsedDuringAuthentication ? user.Email : user.Name;

        public async Task<User> GetUserByLogin(string login, string realm, CancellationToken cancellationToken = default)
        {
            _logger.LogDebug("Get user by login. Realm: {Realm}, Login: {Login}", realm, login);
            if (_options.IsEmailUsedDuringAuthentication)
            {
                _logger.LogDebug("Email is used during authentication. Realm: {Realm}, Login: {Login}", realm, login);
                return await _userRepository.GetByEmail(login, realm, cancellationToken);
            }
            _logger.LogDebug("Subject is used during authentication. Realm: {Realm}, Login: {Login}", realm, login);
            return await _userRepository.GetBySubject(login, realm, cancellationToken);
        }

        public async Task<bool> AtLeastOneUserWithSameEmail(string login, string email, string realm, CancellationToken cancellationToken = default)
        {
            _logger.LogDebug("Check if at least one user with same email exists. Realm: {Realm}, Email: {Email}", realm, email);
            var existingUser = await _userRepository.GetByEmail(email, realm, cancellationToken);
            if (existingUser == null)
            {
                _logger.LogDebug("No user found with email {Email}", email);
                return false;
            }

            if (_options.IsEmailUsedDuringAuthentication)
            {
                _logger.LogDebug("Email is used during authentication. Realm: {Realm}, Login: {Login}", realm, login);
                return existingUser.Email != login;
            }
            
            _logger.LogDebug("Fallback - Subject is used during authentication. Realm: {Realm}, Login: {Login}", realm, login);
            return existingUser.Name != login;
        }

        public async Task<bool> AtLeastOneUserWithSameClaim(string login, string name, string value, string realm, CancellationToken cancellationToken = default)
        {
            _logger.LogDebug("Check if at least one user with same claim exists. Realm: {Realm}, ClaimName: {ClaimName}, ClaimValue: {ClaimValue}", realm, name, value);
            var existingUser = await _userRepository.GetByClaim(name, value, realm, cancellationToken);
            if (existingUser == null)
            {
                _logger.LogDebug("No user found with claim {ClaimName}={ClaimValue}", name, value);
                return false;
            }

            if (_options.IsEmailUsedDuringAuthentication)
            {
                _logger.LogDebug("Email is used during authentication. Realm: {Realm}, Login: {Login}", realm, login);
                return existingUser.Email != login;
            }
            
            _logger.LogDebug("Subject is used during authentication. Realm: {Realm}, Login: {Login}", realm, login);
            return existingUser.Name != login;
        }
    }
}
