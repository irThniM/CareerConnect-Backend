# API route scaffolds

The remaining controller classes reserve module names and route prefixes for later implementation. `ApplicationsController` is implemented and uses role and company-membership checks. `InterviewsController` has moved to the active controllers folder for candidate confirmation/decline; other interview operations remain planned. Add authorization checks before exposing actions from other modules.

The active `FeedController` uses the `AddCareerFeed` migration for posts, comments and interactions. Review the current database and configure relationships before adding entities or migrations for the remaining scaffolds.
